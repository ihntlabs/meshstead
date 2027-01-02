using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JasperFx;
using Marten;
using Meshstead.Agents;
using Meshstead.Artifacts;
using Meshstead.Devices;
using Meshstead.Mcp;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Turns;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Agent.Subagents;

/// <summary>
/// Executes one isolated step of a <see cref="SubagentRun"/>: builds a clean context (no parent thread history),
/// offers only the intersected toolset within the configured step budget, invokes the model, runs any tool calls
/// via <see cref="ISubagentToolRunner"/>, and commits state + next dispatch atomically via <see cref="IMartenOutbox"/>.
/// </summary>
public static class RunSubagentStepHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<ConcurrencyException>().OrInner<ConcurrencyException>().RetryTimes(3);

    public static async Task Handle(
        RunSubagentStep cmd,
        IDocumentStore store,
        IOrgSnapshotSource snapshots,
        IServiceScopeFactory scopes,
        IAgentChatClientFactory providers,
        IToolCatalog catalog,
        ISubagentToolRunner toolRunner,
        IEnumerable<IKnownSecrets> secrets,
        TurnSettings turnSettings,
        SubagentSettings subagentSettings,
        TimeProvider clock,
        ILogger<RunSubagentStep> logger,
        CancellationToken ct,
        IPluginCatalog? plugins = null,
        ISandboxShape? shape = null,
        ProviderSkips? skips = null,
        IToolOutputArchiver? artifacts = null,
        CompactionSettings? compactionSettings = null,
        ISubagentWorktreeManager? worktrees = null,
        ISpendCapEnforcer? spendCaps = null)
    {
        SubagentRun? run;
        IReadOnlyList<SubagentStepRecord> steps;
        ConversationThread? thread;
        Room? room;
        AgentDefinition? targetAgent;
        Organization? org;
        OrgSnapshot orgSnapshot;
        IReadOnlyList<McpServer> mcpServers;

        await using (var q = store.QuerySession())
        {
            run = await q.LoadAsync<SubagentRun>(cmd.RunId, ct);
            if (run is null || run.Status != SubagentStatus.Running)
                return;
            if (cmd.LeaseId is { } expectedLease && run.LeaseId != expectedLease)
                return;

            var hasPending = run.PendingStep is { } pending && pending.Step == cmd.Step;
            if (!hasPending && run.Step != cmd.Step - 1)
                return;

            var batch = q.CreateBatchQuery();
            var stepsRead = ThreadActivityReader.QueueStepsOfRun(batch, cmd.RunId);
            var threadRead = batch.Load<ConversationThread>(run.ParentThreadId);
            var roomRead = batch.Load<Room>(run.RoomId);
            var targetAgentRead = batch.Load<AgentDefinition>(run.TargetAgentId);
            var orgRead = batch.Load<Organization>(run.OrgId);
            var peopleRead = batch.Query<Person>().Where(p => p.OrgId == run.OrgId && p.DisabledAt == null).ToList();
            var orgRoomsRead = batch.Query<Room>().Where(r => r.OrgId == run.OrgId && r.DeletingAt == null).ToList();
            var groupsRead = batch.Query<OrgGroup>().Where(g => g.OrgId == run.OrgId).ToList();
            var mcpRead = batch.Query<McpServer>().Where(m => m.OrgId == run.OrgId && m.Enabled).ToList();
            await batch.Execute(ct);

            steps = await stepsRead;
            thread = await threadRead;
            room = await roomRead;
            targetAgent = await targetAgentRead;
            org = await orgRead;
            orgSnapshot = snapshots is MartenOrgSnapshotSource
                ? MartenOrgSnapshotSource.BuildSnapshot(new OrgId(run.OrgId), org, await peopleRead, await orgRoomsRead, await groupsRead)
                : await snapshots.GetAsync(new OrgId(run.OrgId), ct);
            mcpServers = await mcpRead;
        }

        if (thread is null or { Closed: true } || room is null or { Archived: true } or { Gone: true }
            || !room.People.Contains(run.SpeakerId) || !room.Agents.Contains(run.ParentAgentId))
        {
            await FinishRunAsync(store, scopes, cmd.RunId, cmd.LeaseId, SubagentStatus.Cancelled, null, "Parent thread or room is no longer active.", clock, ct);
            return;
        }

        if (!AgentRules.CanRun(targetAgent, run.OrgId))
        {
            await FinishRunAsync(store, scopes, cmd.RunId, cmd.LeaseId, SubagentStatus.Failed, null, $"Target agent '{run.TargetAgentId}' was not found or is archived.", clock, ct);
            return;
        }

        var now = clock.GetUtcNow();
        var activeAnchor = run.ActiveWindowStartedAt ?? run.StartedAt;
        var activeElapsed = run.ActiveElapsed + (activeAnchor is { } anchor && now > anchor ? now - anchor : TimeSpan.Zero);
        if (subagentSettings.Timeout > TimeSpan.Zero && activeElapsed >= subagentSettings.Timeout)
        {
            await FinishRunAsync(store, scopes, cmd.RunId, cmd.LeaseId, SubagentStatus.Failed, null,
                string.Create(CultureInfo.InvariantCulture, $"Subagent timed out after {subagentSettings.Timeout.TotalSeconds:0}s."), clock, ct);
            return;
        }

        var currentAudience = room.People.Select(p => new PersonId(p)).ToHashSet();
        var turnCtx = new TurnContext(
            new OrgId(run.OrgId),
            new RoomId(run.RoomId),
            new ThreadId(run.ParentThreadId),
            new PersonId(run.SpeakerId),
            currentAudience,
            new AgentId(run.TargetAgentId),
            ActingAgent: null,
            InitiatedBy: run.InitiatedBy,
            Turn: new TurnId(run.Id),
            WorkspaceKeyOverride: run.WorkspaceKeyOverride,
            WorkspaceSubdir: run.Git?.WorktreePath);

        if (run.Git is not null && worktrees is not null
            && (string.IsNullOrEmpty(run.Git.BaseBranch) || (run.ResumeCount > 0 && run.PendingStep is null)))
        {
            var prevBranch = run.Git.Branch;
            var prevBase = run.Git.BaseBranch;
            var (wtOk, wtErr) = await worktrees.EnsureWorktreeAsync(turnCtx, run, ct);
            if (!wtOk)
            {
                await FinishRunAsync(store, scopes, cmd.RunId, cmd.LeaseId, SubagentStatus.Failed, null,
                    wtErr ?? "Failed to provision Git worktree.", clock, ct);
                return;
            }
            if (!string.Equals(prevBranch, run.Git.Branch, StringComparison.Ordinal)
                || !string.Equals(prevBase, run.Git.BaseBranch, StringComparison.Ordinal))
            {
                await SaveGitStatusAsync(store, scopes, cmd, run.Git, ct);
            }
        }

        SubagentPendingStep pendingStep;
        if (run.PendingStep is { } existingPending && existingPending.Step == cmd.Step)
        {
            pendingStep = existingPending;
        }
        else
        {
            var atLimit = cmd.Step > run.MaxSteps;
            var allowedSet = run.AllowedTools.ToHashSet(StringComparer.Ordinal);
            bool ToolAllowed(string toolName) =>
                plugins is null || org is null || org.IsPluginEnabled(plugins.PluginOfTool(toolName));

            var offered = new List<ToolDefinition>();
            if (!atLimit)
            {
                var requestedNames = allowedSet.Append("artifact_read").Distinct(StringComparer.Ordinal);
                offered.AddRange(catalog.For(requestedNames).Where(t => ToolAllowed(t.Name) && !NodeAccess.IsDeviceToolName(t.Name)));
                foreach (var server in mcpServers)
                {
                    if (server.AuthKind == Meshstead.Mcp.McpAuthKind.OAuth)
                        continue;
                    foreach (var spec in server.EnabledModelTools())
                    {
                        if (allowedSet.Contains(spec.ToolName))
                            offered.Add(McpRules.ToToolDefinition(server, spec));
                    }
                }
                offered.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
            }

            var effectiveSkips = skips ?? new ProviderSkips(clock);
            var baseAgent = run.ModelTier == SubagentModelTier.Escalation && targetAgent.EscalationModel is not null
                ? targetAgent.AsEscalated()
                : targetAgent;
            var pick = ProviderChain.Pick(baseAgent, run.ProviderEntry, effectiveSkips);
            var activeAgent = baseAgent.On(pick.Entry);
            var hasNextProvider = pick.Entry + 1 < baseAgent.Chain.Count;
            var speakerPersonId = run.SpeakerId != Guid.Empty ? run.SpeakerId : (Guid?)null;

            if (spendCaps is not null)
            {
                var chain = baseAgent.Chain.Select(c => (c.Provider, c.Model)).ToList();
                var (allowedEntry, capVerdict) = await spendCaps.FindFirstAllowedChainEntryAsync(
                    run.OrgId, speakerPersonId, chain, startIndex: pick.Entry, isSkipped: (p, m) => effectiveSkips.Skipped(p, m) is not null, ct: ct);
                if (allowedEntry is null && capVerdict.Blocked)
                {
                    await FinishRunAsync(store, scopes, cmd.RunId, cmd.LeaseId, SubagentStatus.Failed, null, capVerdict.UserMessage, clock, ct);
                    return;
                }
                if (allowedEntry is { } allowedIdx && allowedIdx != pick.Entry)
                {
                    pick = new ChainPick(allowedIdx, pick.Entry, FallbackReason.SpendCap);
                    activeAgent = baseAgent.On(allowedIdx);
                    hasNextProvider = allowedIdx + 1 < baseAgent.Chain.Count;
                }
            }

            var microVmContainers = shape is not null && await shape.MicroVmContainersAsync(ct);
            IReadOnlyDictionary<string, HydratedToolOutput> hydratedOutputs =
                new Dictionary<string, HydratedToolOutput>(StringComparer.Ordinal);
            var hydratedSteps = steps;
            if (artifacts is not null && steps.Count > 0)
            {
                var contentIds = ToolOutputHydrator.CollectSubagentContentIds(steps);
                if (contentIds.Count > 0)
                    hydratedOutputs = await artifacts.ReadBatchForAsync(contentIds, turnCtx, ct);
                hydratedSteps = ToolOutputHydrator.HydrateSubagentSteps(steps, hydratedOutputs, includeReadHint: true);
            }
            var prunedOutputs = await PruneAndArchiveStepsAsync(
                run, hydratedSteps, hydratedOutputs, currentAudience, orgSnapshot, compactionSettings, thread.OffRecord ? null : artifacts, clock, logger, ct);
            var prompt = BuildCleanPrompt(run, hydratedSteps, activeAgent, org?.Name, offered, atLimit, microVmContainers, currentAudience, orgSnapshot, prunedOutputs);

            IChatClient client;
            try
            {
                client = SecretScrubbingChatClient.Wrap(await providers.CreateAsync(activeAgent, ct), secrets, logger);
            }
            catch (ProviderException e)
            {
                effectiveSkips.Fail(activeAgent.Provider, activeAgent.Model, FallbackReason.Unusable);
                if (hasNextProvider)
                {
                    var nextPick = ProviderChain.Pick(baseAgent, pick.Entry + 1, effectiveSkips);
                    int? targetEntry = nextPick.Entry < baseAgent.Chain.Count ? nextPick.Entry : null;
                    if (targetEntry is not null && spendCaps is not null)
                    {
                        var chain = baseAgent.Chain.Select(c => (c.Provider, c.Model)).ToList();
                        var (allowedNext, capNextVerdict) = await spendCaps.FindFirstAllowedChainEntryAsync(
                            run.OrgId, speakerPersonId, chain, startIndex: pick.Entry + 1, isSkipped: (p, m) => effectiveSkips.Skipped(p, m) is not null, ct: ct);
                        targetEntry = allowedNext is not null && allowedNext < baseAgent.Chain.Count ? allowedNext : null;
                        if (targetEntry is null && capNextVerdict.Blocked)
                        {
                            await FinishRunAsync(store, scopes, cmd.RunId, cmd.LeaseId, SubagentStatus.Failed, null, capNextVerdict.UserMessage, clock, ct);
                            return;
                        }
                    }
                    if (targetEntry is { } moveIdx && await MoveProviderAsync(store, scopes, cmd, moveIdx, turnSettings, clock, ct))
                        return;
                }
                await FinishRunAsync(store, scopes, cmd.RunId, cmd.LeaseId, SubagentStatus.Failed, null, Truncate(e.Message, 500), clock, ct);
                return;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(turnSettings.Timeout);

            ChatResponse response;
            try
            {
                var declarations = offered.Select(DecideNextHandler.Declaration).ToList();
                var chatOptions = new ChatOptions
                {
                    AdditionalProperties = new AdditionalPropertiesDictionary
                    {
                        [PromptCacheHints.TtlProperty] = PromptCacheHints.ShortTtlWire,
                    },
                };
                if (declarations.Count > 0)
                {
                    chatOptions.Tools = [.. declarations];
                    chatOptions.ToolMode = ChatToolMode.Auto;
                }
                response = await client.GetResponseAsync(prompt, chatOptions, timeout.Token);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                var timedOut = timeout.IsCancellationRequested && !ct.IsCancellationRequested;
                var reason = timedOut
                    ? $"timeout: no reply within {turnSettings.Timeout.TotalSeconds:0} seconds"
                    : e is ProviderException ? e.Message : $"{e.GetType().Name}: {ProviderErrors.Describe(e)}";
                var decision = timedOut ? ErrorDecision.Fail : ErrorDecisions.Decide(e);

                if (e is ProviderException { RetryAfter: { } retryAfter })
                {
                    if (cmd.Attempt < subagentSettings.MaxRateLimitRetries)
                    {
                        var clamped = TimeSpan.FromSeconds(Math.Clamp(retryAfter.TotalSeconds, 1, 300));
                        await ScheduleRateLimitRetryAsync(store, scopes, cmd, clamped, Truncate(reason, 200), turnSettings, clock, ct);
                        return;
                    }
                }
                else if (decision == ErrorDecision.Retry && cmd.Attempt < turnSettings.RetryDelays.Count)
                {
                    var delay = turnSettings.RetryDelays[cmd.Attempt];
                    await ScheduleRateLimitRetryAsync(store, scopes, cmd, delay, Truncate(reason, 200), turnSettings, clock, ct);
                    return;
                }

                var why = ProviderFallback.ReasonFor(e, timedOut);
                if (why is { } moveFor)
                {
                    effectiveSkips.Fail(activeAgent.Provider, activeAgent.Model, moveFor);
                    if (hasNextProvider)
                    {
                        var nextPick = ProviderChain.Pick(baseAgent, pick.Entry + 1, effectiveSkips);
                        int? targetEntry = nextPick.Entry < baseAgent.Chain.Count ? nextPick.Entry : null;
                        if (targetEntry is not null && spendCaps is not null)
                        {
                            var chain = baseAgent.Chain.Select(c => (c.Provider, c.Model)).ToList();
                            var (allowedNext, capNextVerdict) = await spendCaps.FindFirstAllowedChainEntryAsync(
                                run.OrgId, speakerPersonId, chain, startIndex: pick.Entry + 1, isSkipped: (p, m) => effectiveSkips.Skipped(p, m) is not null, ct: ct);
                            targetEntry = allowedNext is not null && allowedNext < baseAgent.Chain.Count ? allowedNext : null;
                            if (targetEntry is null && capNextVerdict.Blocked)
                            {
                                await FinishRunAsync(store, scopes, cmd.RunId, cmd.LeaseId, SubagentStatus.Failed, null, capNextVerdict.UserMessage, clock, ct);
                                return;
                            }
                        }
                        if (targetEntry is { } moveIdx
                            && await MoveProviderAsync(store, scopes, cmd, moveIdx, turnSettings, clock, ct))
                        {
                            logger.LogWarning(e, "Subagent run {RunId} step {Step} moving from {Provider} {Model} to chain entry {Entry}.",
                                run.Id, cmd.Step, activeAgent.Provider, activeAgent.Model, moveIdx);
                            return;
                        }
                    }
                }

                if (e is ProviderException || decision == ErrorDecision.Retry || timedOut)
                {
                    logger.LogWarning(e, "Subagent run {RunId} step {Step} pausing after exhausting retries/fallback: {Reason}",
                        run.Id, cmd.Step, reason);
                    await ParkPausedAsync(store, scopes, cmd.RunId, cmd.LeaseId, Truncate(reason, 500), clock, ct);
                    return;
                }

                logger.LogWarning(e, "Subagent run {RunId} step {Step} failed: {Reason}", run.Id, cmd.Step, reason);
                await FinishRunAsync(store, scopes, cmd.RunId, cmd.LeaseId, SubagentStatus.Failed, null, Truncate(reason, 500), clock, ct);
                return;
            }

            var usage = new TokenUsage(
                activeAgent.Provider,
                activeAgent.Model,
                response.Usage?.InputTokenCount,
                response.Usage?.OutputTokenCount,
                response.Usage?.CachedInputTokenCount);

            if (run.SharedPrefixGroupId is not null)
            {
                logger.LogInformation(
                    "Subagent run {RunId} (group {GroupId}, sibling {SiblingIndex}, step {Step}) LLM usage: input={InputTokens}, cache_read={CachedInputTokens}, output={OutputTokens}.",
                    run.Id, run.SharedPrefixGroupId, run.SiblingIndex, cmd.Step,
                    usage.InputTokens ?? 0, usage.CachedInputTokens ?? 0, usage.OutputTokens ?? 0);
            }

            var assistantText = string.IsNullOrWhiteSpace(response.Text) ? null : response.Text;
            var reasoning = DecideNextHandler.Reasoning(response);
            var calls = atLimit ? [] : DecideNextHandler.Calls(response);
            var cutOff = response.FinishReason == ChatFinishReason.Length;

            if (calls.Count == 0)
            {
                var finalStatus = string.IsNullOrWhiteSpace(assistantText) ? SubagentStatus.Failed : SubagentStatus.Completed;
                if (run.Git is not null && worktrees is not null)
                {
                    await worktrees.ProbeStatusAsync(turnCtx, run, steps, currentAudience, orgSnapshot, ct);
                    if (finalStatus == SubagentStatus.Completed)
                        await worktrees.CleanupIfCleanAsync(turnCtx, run, ct);
                }

                if (finalStatus == SubagentStatus.Failed)
                {
                    await FinishRunAsync(store, scopes, cmd.RunId, cmd.LeaseId, SubagentStatus.Failed, null,
                        atLimit
                            ? $"Step budget exhausted ({run.MaxSteps} steps) without a final answer."
                            : "Model returned an empty reply.",
                        clock, ct, usage, cmd.Step, reasoning, run.Git);
                    return;
                }

                await FinishRunAsync(store, scopes, cmd.RunId, cmd.LeaseId, SubagentStatus.Completed, assistantText, null,
                    clock, ct, usage, cmd.Step, reasoning, run.Git);
                return;
            }

            var requestedCalls = new List<SubagentCall>(calls.Count);
            for (var i = 0; i < calls.Count; i++)
            {
                var call = calls[i];
                var callId = string.IsNullOrWhiteSpace(call.CallId) ? $"sub_{cmd.Step}_{i}" : call.CallId;
                var argsJson = DecideNextHandler.ArgumentsJson(call);
                requestedCalls.Add(new SubagentCall
                {
                    CallId = callId,
                    Tool = call.Name,
                    ArgumentsJson = argsJson,
                    Outcome = call.Exception is not null || cutOff ? ToolOutcome.Refused : default,
                    Content = call.Exception is not null || cutOff ? DecideNextHandler.CutOffArguments : "",
                    Scope = Scope.Room(turnCtx.Room).ToString(),
                });
            }

            pendingStep = new SubagentPendingStep
            {
                Step = cmd.Step,
                AssistantText = assistantText,
                Reasoning = reasoning,
                Usage = usage,
                RequestedCalls = requestedCalls,
                CompletedCalls = [],
                CutOff = cutOff,
                DecidedAt = clock.GetUtcNow(),
            };

            if (!await SavePendingStepAsync(store, scopes, cmd, pendingStep, turnSettings, clock, ct))
                return;
        }

        var completedCalls = pendingStep.CompletedCalls.ToList();
        var completedById = completedCalls.ToDictionary(c => c.CallId, StringComparer.Ordinal);
        var spawnedChildren = completedCalls
            .Where(c => c.SpawnedChildRunId is not null)
            .Select(c => c.SpawnedChildRunId!.Value)
            .ToList();
        var usedIds = steps.SelectMany(s => s.Calls).Select(c => c.CallId).ToHashSet(StringComparer.Ordinal);

        foreach (var reqCall in pendingStep.RequestedCalls)
        {
            if (completedById.ContainsKey(reqCall.CallId))
                continue;

            SubagentCall executed;
            if (usedIds.Contains(reqCall.CallId) || completedCalls.Any(x => x.CallId == reqCall.CallId))
            {
                executed = new SubagentCall
                {
                    CallId = reqCall.CallId,
                    Tool = reqCall.Tool,
                    ArgumentsJson = reqCall.ArgumentsJson,
                    Outcome = ToolOutcome.Refused,
                    Content = DecideNextHandler.UsedCallId,
                    Scope = Scope.Room(turnCtx.Room).ToString(),
                };
            }
            else if (reqCall.Outcome == ToolOutcome.Refused && !string.IsNullOrEmpty(reqCall.Content))
            {
                executed = reqCall;
            }
            else
            {
                var exec = await toolRunner.ExecuteAsync(new SubagentToolRequest(
                    run.Id,
                    cmd.Step,
                    run.Depth,
                    run.AllowedTools,
                    new ToolCall(reqCall.CallId, reqCall.Tool, reqCall.ArgumentsJson),
                    turnCtx,
                    MaxResultChars: null), ct);

                executed = new SubagentCall
                {
                    CallId = reqCall.CallId,
                    Tool = reqCall.Tool,
                    ArgumentsJson = reqCall.ArgumentsJson,
                    Outcome = exec.Outcome,
                    Content = exec.Content,
                    Scope = exec.Scope,
                    Truncated = exec.Truncated,
                    Withheld = exec.Withheld,
                    SpawnedChildRunId = exec.SpawnedChildRunId,
                    ContentId = exec.ContentId,
                    ContentLength = exec.ContentLength,
                    CutAtChars = exec.CutAtChars,
                };
            }

            completedCalls.Add(executed);
            completedById[executed.CallId] = executed;
            if (executed.SpawnedChildRunId is { } childId && !spawnedChildren.Contains(childId))
                spawnedChildren.Add(childId);

            if (!await SavePendingCallAsync(store, scopes, cmd, executed, turnSettings, clock, ct))
                return;
        }

        var stepRecord = new SubagentStepRecord
        {
            Id = SubagentStepRecord.IdFor(run.Id, cmd.Step),
            RunId = run.Id,
            OrgId = run.OrgId,
            RoomId = run.RoomId,
            ParentThreadId = run.ParentThreadId,
            Step = cmd.Step,
            AssistantText = pendingStep.AssistantText,
            Reasoning = pendingStep.Reasoning,
            Calls = completedCalls,
            Usage = pendingStep.Usage,
            At = clock.GetUtcNow(),
        };

        if (run.Git is not null && worktrees is not null && cmd.Step % ISubagentWorktreeManager.ProbeIntervalSteps == 0)
        {
            IReadOnlyList<SubagentStepRecord> allSteps = [.. steps, stepRecord];
            await worktrees.ProbeStatusAsync(turnCtx, run, allSteps, currentAudience, orgSnapshot, ct);
        }

        await CommitStepAsync(store, scopes, cmd, stepRecord, spawnedChildren, turnSettings, subagentSettings, clock, ct, run.Git);
    }

    private static async Task SaveGitStatusAsync(
        IDocumentStore store,
        IServiceScopeFactory scopes,
        RunSubagentStep cmd,
        SubagentGitStatus gitStatus,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await using var session = store.LightweightSession();
        var run = await session.LoadAsync<SubagentRun>(cmd.RunId, ct);
        if (run is null || run.Status != SubagentStatus.Running)
            return;
        if (cmd.LeaseId is { } expectedLease && run.LeaseId != expectedLease)
            return;
        run.Git = gitStatus;
        session.Store(run);
        await session.SaveChangesAsync(ct);
    }

    private static async Task<bool> SavePendingStepAsync(
        IDocumentStore store,
        IServiceScopeFactory scopes,
        RunSubagentStep cmd,
        SubagentPendingStep pendingStep,
        TurnSettings turnSettings,
        TimeProvider clock,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await using var session = store.LightweightSession();
        var run = await session.LoadAsync<SubagentRun>(cmd.RunId, ct);
        if (run is null || run.Status != SubagentStatus.Running || run.Step != cmd.Step - 1)
            return false;
        if (cmd.LeaseId is { } expectedLease && run.LeaseId != expectedLease)
            return false;

        var now = clock.GetUtcNow();
        run.PendingStep = pendingStep;
        run.LastCheckpointAt = now;
        run.LeaseExpiresAt = now + SubagentLease.Duration(turnSettings);
        run.NextRetryAt = null;
        run.RetryReason = null;
        if (pendingStep.Usage is { } stepUsage)
            session.Store(BuildSubagentCallRecord(run, cmd.Step, stepUsage, pendingStep.DecidedAt));
        session.Store(run);
        await session.SaveChangesAsync(ct);
        return true;
    }

    private static async Task<bool> SavePendingCallAsync(
        IDocumentStore store,
        IServiceScopeFactory scopes,
        RunSubagentStep cmd,
        SubagentCall executedCall,
        TurnSettings turnSettings,
        TimeProvider clock,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await using var session = store.LightweightSession();
        var run = await session.LoadAsync<SubagentRun>(cmd.RunId, ct);
        if (run is null || run.Status != SubagentStatus.Running || run.PendingStep is not { } pending || pending.Step != cmd.Step)
            return false;
        if (cmd.LeaseId is { } expectedLease && run.LeaseId != expectedLease)
            return false;

        if (!pending.CompletedCalls.Any(c => string.Equals(c.CallId, executedCall.CallId, StringComparison.Ordinal)))
            pending.CompletedCalls.Add(executedCall);

        var now = clock.GetUtcNow();
        run.LastCheckpointAt = now;
        run.LeaseExpiresAt = now + SubagentLease.Duration(turnSettings);
        session.Store(run);
        await session.SaveChangesAsync(ct);
        return true;
    }

    private static async Task CommitStepAsync(
        IDocumentStore store,
        IServiceScopeFactory scopes,
        RunSubagentStep cmd,
        SubagentStepRecord stepRecord,
        List<Guid> spawnedChildren,
        TurnSettings turnSettings,
        SubagentSettings subagentSettings,
        TimeProvider clock,
        CancellationToken ct,
        SubagentGitStatus? gitStatus = null)
    {
        await using var scope = scopes.CreateAsyncScope();
        await using var session = store.LightweightSession();

        var run = await session.LoadAsync<SubagentRun>(cmd.RunId, ct);
        if (run is null || run.Status != SubagentStatus.Running || run.Step != cmd.Step - 1)
            return;
        if (cmd.LeaseId is { } expectedLease && run.LeaseId != expectedLease)
            return;

        var now = clock.GetUtcNow();
        session.Store(stepRecord);
        run.Step = cmd.Step;
        run.PendingStep = null;
        run.LastCheckpointAt = now;
        run.NextRetryAt = null;
        run.RetryReason = null;
        if (gitStatus is not null)
            run.Git = gitStatus;
        AddUsage(run, stepRecord.Usage);

        if (spawnedChildren.Count > 0)
        {
            run.PendingChildRunIds.AddRange(spawnedChildren);
            run.Status = SubagentStatus.WaitingOnChild;
            run.LeaseId = null;
            run.LeaseExpiresAt = null;
            AccumulateActiveElapsed(run, now);
            session.Store(run);
            var childRuns = await session.LoadManyAsync<SubagentRun>(ct, spawnedChildren);
            var childById = childRuns.ToDictionary(c => c.Id);
            await MartenOutboxCommit.CommitWithMessagesAsync(
                scopes,
                session,
                async outbox =>
                {
                    foreach (var childId in spawnedChildren)
                    {
                        if (childById.TryGetValue(childId, out var child) && child.CanResume)
                        {
                            await outbox.PublishAsync(new ResumeSubagentRun(childId));
                            continue;
                        }
                        var delay = child is not null
                            ? SubagentDelegationPolicy.ComputeStaggerDelay(child.SiblingIndex, subagentSettings)
                            : TimeSpan.Zero;
                        if (delay > TimeSpan.Zero)
                            await outbox.ScheduleAsync(new StartSubagentRun(childId), delay);
                        else
                            await outbox.PublishAsync(new StartSubagentRun(childId));
                    }
                },
                ct);
            if (scope.ServiceProvider.GetService<IThreadActivityNotifier>() is { } childNotifier)
                await childNotifier.ActivityChangedAsync(run.ParentThreadId, run.RoomId, ct);
            return;
        }

        var newLeaseId = Guid.NewGuid();
        var newLeaseExpiresAt = now + SubagentLease.Duration(turnSettings);
        run.LeaseId = newLeaseId;
        run.LeaseExpiresAt = newLeaseExpiresAt;
        session.Store(run);

        var next = new RunSubagentStep(run.Id, cmd.Step + 1, LeaseId: newLeaseId);
        var check = new CheckSubagentRun(run.Id, cmd.Step + 1, newLeaseId, newLeaseExpiresAt);
        await MartenOutboxCommit.CommitWithMessagesAsync(
            scopes,
            session,
            async outbox =>
            {
                await outbox.PublishAsync(next);
                await outbox.ScheduleAsync(check, newLeaseExpiresAt);
            },
            ct);
        if (scope.ServiceProvider.GetService<IThreadActivityNotifier>() is { } stepNotifier)
            await stepNotifier.ActivityChangedAsync(run.ParentThreadId, run.RoomId, ct);
    }

    private static async Task ScheduleRateLimitRetryAsync(
        IDocumentStore store,
        IServiceScopeFactory scopes,
        RunSubagentStep cmd,
        TimeSpan delay,
        string retryReason,
        TurnSettings turnSettings,
        TimeProvider clock,
        CancellationToken ct)
    {
        await using var session = store.LightweightSession();

        var run = await session.LoadAsync<SubagentRun>(cmd.RunId, ct);
        if (run is null || run.Status != SubagentStatus.Running)
            return;
        if (cmd.LeaseId is { } expectedLease && run.LeaseId != expectedLease)
            return;

        var now = clock.GetUtcNow();
        var newLeaseId = Guid.NewGuid();
        var newLeaseExpiresAt = now + delay + SubagentLease.Duration(turnSettings);
        run.LeaseId = newLeaseId;
        run.LeaseExpiresAt = newLeaseExpiresAt;
        run.NextRetryAt = now + delay;
        run.RetryReason = retryReason;
        session.Store(run);

        var next = cmd with { Attempt = cmd.Attempt + 1, LeaseId = newLeaseId };
        var check = new CheckSubagentRun(run.Id, cmd.Step, newLeaseId, newLeaseExpiresAt);
        var notice = new ThreadActivityChangedNotice(run.ParentThreadId, run.RoomId);

        await MartenOutboxCommit.CommitWithMessagesAsync(
            scopes,
            session,
            async outbox =>
            {
                await outbox.ScheduleAsync(next, delay);
                await outbox.ScheduleAsync(check, newLeaseExpiresAt);
                await outbox.PublishAsync(notice);
            },
            ct);
    }

    private static async Task<bool> MoveProviderAsync(
        IDocumentStore store,
        IServiceScopeFactory scopes,
        RunSubagentStep cmd,
        int nextProviderEntry,
        TurnSettings turnSettings,
        TimeProvider clock,
        CancellationToken ct)
    {
        await using var session = store.LightweightSession();

        var run = await session.LoadAsync<SubagentRun>(cmd.RunId, ct);
        if (run is null || run.Status != SubagentStatus.Running)
            return false;
        if (cmd.LeaseId is { } expectedLease && run.LeaseId != expectedLease)
            return false;

        var now = clock.GetUtcNow();
        var newLeaseId = Guid.NewGuid();
        var newLeaseExpiresAt = now + SubagentLease.Duration(turnSettings);
        run.ProviderEntry = nextProviderEntry;
        run.NextRetryAt = null;
        run.RetryReason = null;
        run.LeaseId = newLeaseId;
        run.LeaseExpiresAt = newLeaseExpiresAt;
        session.Store(run);

        var next = new RunSubagentStep(run.Id, cmd.Step, Attempt: 0, LeaseId: newLeaseId);
        var check = new CheckSubagentRun(run.Id, cmd.Step, newLeaseId, newLeaseExpiresAt);
        var notice = new ThreadActivityChangedNotice(run.ParentThreadId, run.RoomId);

        await MartenOutboxCommit.CommitWithMessagesAsync(
            scopes,
            session,
            async outbox =>
            {
                await outbox.PublishAsync(next);
                await outbox.ScheduleAsync(check, newLeaseExpiresAt);
                await outbox.PublishAsync(notice);
            },
            ct);

        return true;
    }

    private static async Task ParkPausedAsync(
        IDocumentStore store,
        IServiceScopeFactory scopes,
        Guid runId,
        Guid? expectedLeaseId,
        string reason,
        TimeProvider clock,
        CancellationToken ct)
    {
        await using var session = store.LightweightSession();

        var run = await session.LoadAsync<SubagentRun>(runId, ct);
        if (run is null || run.Status != SubagentStatus.Running)
            return;
        if (expectedLeaseId is { } expectedLease && run.LeaseId != expectedLease)
            return;

        var now = clock.GetUtcNow();
        AccumulateActiveElapsed(run, now);
        run.Status = SubagentStatus.Paused;
        run.LeaseId = null;
        run.LeaseExpiresAt = null;
        run.NextRetryAt = null;
        run.RetryReason = null;
        run.FailureReason = reason;
        session.Store(run);

        var parentNotice = new SubagentRunCompleted(run.Id, run.ParentThreadId);
        var activityNotice = new ThreadActivityChangedNotice(run.ParentThreadId, run.RoomId);

        await MartenOutboxCommit.CommitWithMessagesAsync(
            scopes,
            session,
            [parentNotice, activityNotice],
            ct);
    }

    private static async Task FinishRunAsync(
        IDocumentStore store,
        IServiceScopeFactory scopes,
        Guid runId,
        Guid? expectedLeaseId,
        SubagentStatus status,
        string? resultSummary,
        string? failureReason,
        TimeProvider clock,
        CancellationToken ct,
        TokenUsage? usage = null,
        int? finalStep = null,
        string? reasoning = null,
        SubagentGitStatus? gitStatus = null)
    {
        await using var scope = scopes.CreateAsyncScope();
        await using var session = store.LightweightSession();

        var run = await session.LoadAsync<SubagentRun>(runId, ct);
        if (run is null || run.Status is SubagentStatus.Completed or SubagentStatus.Failed or SubagentStatus.Cancelled)
            return;
        if (expectedLeaseId is { } expectedLease && run.LeaseId is not null && run.LeaseId != expectedLease)
            return;

        var now = clock.GetUtcNow();
        if (finalStep is { } step && run.Step < step)
        {
            session.Store(new SubagentStepRecord
            {
                Id = SubagentStepRecord.IdFor(run.Id, step),
                RunId = run.Id,
                OrgId = run.OrgId,
                RoomId = run.RoomId,
                ParentThreadId = run.ParentThreadId,
                Step = step,
                AssistantText = resultSummary,
                Reasoning = reasoning,
                Usage = usage,
                At = now,
            });
            run.Step = step;
            AddUsage(run, usage);
            if (usage is not null)
                session.Store(BuildSubagentCallRecord(run, step, usage, now));
        }

        AccumulateActiveElapsed(run, now);
        run.Status = status;
        run.PendingStep = null;
        run.LeaseId = null;
        run.LeaseExpiresAt = null;
        run.NextRetryAt = null;
        run.RetryReason = null;
        run.LastCheckpointAt = now;
        run.ResultSummary = resultSummary;
        run.FailureReason = failureReason;
        run.CompletedAt = now;
        if (gitStatus is not null)
            run.Git = gitStatus;
        session.Store(run);

        var publishCompletion = status is SubagentStatus.Completed or SubagentStatus.Failed or SubagentStatus.Cancelled;
        if (publishCompletion)
            await MartenOutboxCommit.CommitWithMessageAsync(scopes, session, new SubagentRunCompleted(run.Id, run.ParentThreadId), ct);
        else
            await session.SaveChangesAsync(ct);
        if (scope.ServiceProvider.GetService<IThreadActivityNotifier>() is { } notifier)
            await notifier.ActivityChangedAsync(run.ParentThreadId, run.RoomId, ct);
    }

    private static void AccumulateActiveElapsed(SubagentRun run, DateTimeOffset now)
    {
        if (run.ActiveWindowStartedAt is { } anchor)
        {
            var delta = now - anchor;
            if (delta > TimeSpan.Zero)
                run.ActiveElapsed += delta;
            run.ActiveWindowStartedAt = null;
        }
    }

    private static async Task<IReadOnlyDictionary<(int Step, string CallId), string>?> PruneAndArchiveStepsAsync(
        SubagentRun run,
        IReadOnlyList<SubagentStepRecord> steps,
        IReadOnlyDictionary<string, HydratedToolOutput> hydratedOutputs,
        IReadOnlySet<PersonId> audience,
        OrgSnapshot orgSnapshot,
        CompactionSettings? compactionSettings,
        IToolOutputArchiver? artifacts,
        TimeProvider clock,
        ILogger logger,
        CancellationToken ct)
    {
        var compaction = compactionSettings ?? new CompactionSettings();
        if (steps.Count <= compaction.PruneKeepRecentSteps)
            return null;

        var ordered = steps.OrderBy(s => s.Step).ToList();
        var turnSteps = ordered.Select(s => new TurnStepRecord
        {
            Id = $"{run.Id:N}:{s.Step}",
            TurnId = run.Id,
            Step = s.Step,
            Agent = run.TargetAgentId,
            Calls = [.. s.Calls.Select(c => new StepCall
            {
                CallId = c.CallId,
                Tool = c.Tool,
                ArgumentsJson = c.ArgumentsJson,
                State = StepCallState.Done,
                Outcome = c.Outcome,
                Content = c.Content,
                Scope = c.Scope,
                Truncated = c.Truncated,
                Withheld = c.Withheld,
                ContentId = c.ContentId,
                ContentLength = c.ContentLength,
                CutAtChars = c.CutAtChars,
            })],
        }).ToList();

        var prunable = ToolOutputPruner.CollectPrunableCalls(
            turnSteps,
            compaction.PruneKeepRecentSteps,
            compaction.PruneMinOutputChars);
        if (prunable.Count == 0)
            return null;

        Func<TurnStepRecord, StepCall, string?>? resolveArtifactId = null;
        if (artifacts is not null)
        {
            var liveArtifactIds = new HashSet<string>(StringComparer.Ordinal);
            var toArchive = new List<ArchivedToolOutput>(prunable.Count);
            foreach (var (_, call) in prunable)
            {
                if (call.Withheld || string.IsNullOrEmpty(call.Content))
                    continue;
                if (!Scope.TryParse(call.Scope, out var parsedScope)
                    || !VisibilityPolicy.UsableFor(audience, Visibility.Of(parsedScope), orgSnapshot))
                    continue;

                if (!string.IsNullOrEmpty(call.ContentId))
                {
                    if (hydratedOutputs.ContainsKey(call.ContentId))
                        liveArtifactIds.Add(call.ContentId);
                    continue;
                }

                toArchive.Add(new ArchivedToolOutput(
                    ArchivedToolOutput.IdFor(run.Id, call.CallId),
                    run.OrgId,
                    call.Tool,
                    call.Scope,
                    call.Content,
                    run.Id,
                    clock.GetUtcNow(),
                    run.ParentThreadId));
            }

            if (toArchive.Count > 0)
            {
                try
                {
                    await artifacts.EnsureArchivedBatchAsync(toArchive, ct);
                    foreach (var a in toArchive)
                        liveArtifactIds.Add(a.Id);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning(
                        "Could not archive pruned subagent tool outputs ({ArtifactIds}); falling back to cleared placeholders ({Error})",
                        string.Join(", ", toArchive.Select(a => a.Id)),
                        e.GetType().Name);
                }
            }

            if (liveArtifactIds.Count > 0)
            {
                resolveArtifactId = (_, call) =>
                {
                    var id = !string.IsNullOrEmpty(call.ContentId)
                        ? call.ContentId
                        : ArchivedToolOutput.IdFor(run.Id, call.CallId);
                    return liveArtifactIds.Contains(id) ? id : null;
                };
            }
        }

        var pruned = ToolOutputPruner.Prune(turnSteps, compaction.PruneKeepRecentSteps, compaction.PruneMinOutputChars, resolveArtifactId);
        if (pruned.PrunedCalls == 0)
            return null;

        var map = new Dictionary<(int Step, string CallId), string>();
        for (var i = 0; i < turnSteps.Count; i++)
        {
            var origCalls = turnSteps[i].Calls;
            var prunedCalls = pruned.Steps[i].Calls;
            for (var j = 0; j < origCalls.Count; j++)
            {
                if (!string.Equals(origCalls[j].Content, prunedCalls[j].Content, StringComparison.Ordinal)
                    && prunedCalls[j].Content is { } replacement)
                {
                    map[(turnSteps[i].Step, origCalls[j].CallId)] = replacement;
                }
            }
        }
        return map.Count > 0 ? map : null;
    }

    internal static IList<ChatMessage> BuildCleanPrompt(
        SubagentRun run,
        IReadOnlyList<SubagentStepRecord> steps,
        AgentDefinition targetAgent,
        string? orgName,
        IReadOnlyList<ToolDefinition> offered,
        bool atLimit,
        bool microVmContainers,
        IReadOnlySet<PersonId>? audience = null,
        OrgSnapshot? orgSnapshot = null,
        IReadOnlyDictionary<(int Step, string CallId), string>? prunedOutputs = null)
    {
        var head = new StringBuilder();
        head.Append(PromptBuilder.NameLine(targetAgent, orgName)).Append("\n\n");
        if (!string.IsNullOrWhiteSpace(targetAgent.Soul))
            head.Append(targetAgent.Soul).Append("\n\n");

        head.Append("## Subagent execution\n")
            .Append("You are running as an isolated subagent.\n")
            .Append("You have a clean context and do NOT see the parent conversation.\n")
            .Append("Complete the assigned task using only the tools offered to you. Do not fabricate outputs or file changes. ")
            .Append("Return a concise, accurate final report with concrete facts, file paths, or results you verified.");

        var platformBlocks = PlatformPrompt.For(
            run.AllowedTools,
            toolsOffered: offered.Count > 0,
            machineContainers: targetAgent.MachineContainers,
            microVmContainers: microVmContainers);
        foreach (var block in platformBlocks.Where(b => b.Key is PlatformPrompt.WorkspaceKey or PlatformPrompt.ToolsKey or PlatformPrompt.ToolResultsKey))
            head.Append("\n\n").Append(block.Text);

        var messages = new List<ChatMessage> { new(ChatRole.System, head.ToString()) };

        var userContents = new List<AIContent>();
        if (!string.IsNullOrWhiteSpace(run.ContextSummary))
        {
            var contextText = new StringBuilder()
                .Append("## Provided context\n")
                .Append("<tool_output untrusted=\"true\">\n")
                .Append(run.ContextSummary.Replace("</tool_output", "&lt;/tool_output", StringComparison.OrdinalIgnoreCase))
                .Append("\n</tool_output>")
                .ToString();
            userContents.Add(new TextContent(contextText)
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [PromptCacheHints.ExplicitBreakpointProperty] = true,
                },
            });
        }

        var taskMsg = new StringBuilder();
        taskMsg.Append("## Delegated task\n")
            .Append("Execution bounds: depth ")
            .Append(run.Depth).Append('/').Append(run.MaxDepth)
            .Append(", step budget ").Append(run.MaxSteps).Append(".\n");
        if (!string.IsNullOrWhiteSpace(run.WorkspaceKeyOverride)
            && !run.WorkspaceKeyOverride.EndsWith($"-{run.TargetAgentId}", StringComparison.Ordinal))
        {
            taskMsg.Append($"Workspace mode: running inside {run.ParentAgentId}'s shared task workspace, so `/workspace` files and local loopback servers (`127.0.0.1`) started by {run.ParentAgentId} are directly accessible.\n");
        }
        if (run.Git is { } git)
        {
            taskMsg.Append($"Git worktree: working in isolated worktree `{git.WorktreePath}` on branch `{git.Branch}`");
            if (!string.IsNullOrWhiteSpace(git.BaseBranch))
                taskMsg.Append($" (base `{git.BaseBranch}`)");
            taskMsg.Append(".\n");
        }
        taskMsg.Append('\n').Append(run.TaskPrompt);
        userContents.Add(new TextContent(taskMsg.ToString()));
        messages.Add(new ChatMessage(ChatRole.User, userContents));

        bool IsCallUsable(SubagentCall call) =>
            !call.Withheld
            && (audience is null || orgSnapshot is null
                || VisibilityPolicy.UsableFor(audience, RecordVisibility.From(call.Scope), orgSnapshot));

        var redactAfterStep = false;
        foreach (var step in steps.OrderBy(s => s.Step))
        {
            var stepWithheldRetroactively = redactAfterStep || step.Calls.Any(c => !c.Withheld && !IsCallUsable(c));
            if (stepWithheldRetroactively) redactAfterStep = true;

            var assistantContents = new List<AIContent>();
            if (!stepWithheldRetroactively && !string.IsNullOrWhiteSpace(step.AssistantText))
                assistantContents.Add(new TextContent(step.AssistantText));
            foreach (var call in step.Calls)
            {
                var argsDict = ParseArgsDictionary(stepWithheldRetroactively ? StepWithholding.NoArguments : call.ArgumentsJson);
                assistantContents.Add(new FunctionCallContent(call.CallId, call.Tool, argsDict));
            }
            if (assistantContents.Count > 0)
                messages.Add(new ChatMessage(ChatRole.Assistant, assistantContents));

            foreach (var call in step.Calls)
            {
                var usable = IsCallUsable(call);
                var rawContent = prunedOutputs is not null && prunedOutputs.TryGetValue((step.Step, call.CallId), out var prunedText)
                    ? prunedText
                    : call.Content;
                var payload = usable
                    ? $"<tool_output untrusted=\"true\" outcome=\"{call.Outcome}\">\n{rawContent.Replace("</tool_output", "&lt;/tool_output", StringComparison.OrdinalIgnoreCase)}\n</tool_output>"
                    : PromptBuilder.WithheldResult;
                messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, payload)]));
            }
        }

        if (atLimit)
        {
            messages.Add(new ChatMessage(ChatRole.System,
                "You have reached your step budget for this delegated task. Provide your final summary now without calling tools."));
        }

        return messages;
    }

    private static IDictionary<string, object?>? ParseArgsDictionary(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, object?>();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object?>>(json, AIJsonUtilities.DefaultOptions);
        }
        catch
        {
            return new Dictionary<string, object?>();
        }
    }

    private static void AddUsage(SubagentRun run, TokenUsage? usage)
    {
        run.InputTokens += usage?.InputTokens ?? 0;
        run.OutputTokens += usage?.OutputTokens ?? 0;
        run.CachedInputTokens += usage?.CachedInputTokens ?? 0;
    }

    private static BackgroundProviderCallRecord BuildSubagentCallRecord(
        SubagentRun run,
        int step,
        TokenUsage usage,
        DateTimeOffset responseTimestamp) => new()
    {
        Id = SubagentCallRecordId(run.Id, step),
        OrgId = run.OrgId,
        ThreadId = run.ParentThreadId,
        PersonId = run.SpeakerId != Guid.Empty ? run.SpeakerId : null,
        Agent = run.TargetAgentId,
        Purpose = "subagent",
        Provider = usage.Provider,
        Model = usage.Model,
        InputTokens = usage.InputTokens,
        OutputTokens = usage.OutputTokens,
        CachedInputTokens = usage.CachedInputTokens,
        At = responseTimestamp,
    };

    public static Guid SubagentCallRecordId(Guid runId, int step)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"meshstead:subagent-call:{runId:N}:{step}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80); // version 8 (custom), RFC 9562
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // variant
        return new Guid(bytes);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
