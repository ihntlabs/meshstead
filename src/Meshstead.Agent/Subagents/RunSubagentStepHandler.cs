using System.Globalization;
using System.Text;
using System.Text.Json;
using JasperFx;
using Marten;
using Meshstead.Agents;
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
        ISandboxShape? shape = null)
    {
        SubagentRun? run;
        ConversationThread? thread;
        Room? room;
        AgentDefinition? targetAgent;
        Organization? org;
        OrgSnapshot orgSnapshot;
        IReadOnlyList<McpServer> mcpServers;

        await using (var q = store.QuerySession())
        {
            run = await q.LoadAsync<SubagentRun>(cmd.RunId, ct);
            if (run is null || run.Status != SubagentStatus.Running || run.Step != cmd.Step - 1)
                return;

            var batch = q.CreateBatchQuery();
            var threadRead = batch.Load<ConversationThread>(run.ParentThreadId);
            var roomRead = batch.Load<Room>(run.RoomId);
            var targetAgentRead = batch.Load<AgentDefinition>(run.TargetAgentId);
            var orgRead = batch.Load<Organization>(run.OrgId);
            var peopleRead = batch.Query<Person>().Where(p => p.OrgId == run.OrgId && p.DisabledAt == null).ToList();
            var orgRoomsRead = batch.Query<Room>().Where(r => r.OrgId == run.OrgId && r.DeletingAt == null).ToList();
            var groupsRead = batch.Query<OrgGroup>().Where(g => g.OrgId == run.OrgId).ToList();
            var mcpRead = batch.Query<McpServer>().Where(m => m.OrgId == run.OrgId && m.Enabled).ToList();
            await batch.Execute(ct);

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
            await FinishRunAsync(store, scopes, cmd.RunId, SubagentStatus.Cancelled, null, "Parent thread or room is no longer active.", clock, ct);
            return;
        }

        if (targetAgent is null || targetAgent.OrgId != run.OrgId)
        {
            await FinishRunAsync(store, scopes, cmd.RunId, SubagentStatus.Failed, null, $"Target agent '{run.TargetAgentId}' was not found.", clock, ct);
            return;
        }

        var now = clock.GetUtcNow();
        if (subagentSettings.Timeout > TimeSpan.Zero && run.StartedAt is { } started && now - started >= subagentSettings.Timeout)
        {
            await FinishRunAsync(store, scopes, cmd.RunId, SubagentStatus.Failed, null,
                string.Create(CultureInfo.InvariantCulture, $"Subagent timed out after {subagentSettings.Timeout.TotalSeconds:0}s."), clock, ct);
            return;
        }

        var atLimit = cmd.Step > run.MaxSteps;
        var allowedSet = run.AllowedTools.ToHashSet(StringComparer.Ordinal);
        bool ToolAllowed(string toolName) =>
            plugins is null || org is null || org.IsPluginEnabled(plugins.PluginOfTool(toolName));

        var offered = new List<ToolDefinition>();
        if (!atLimit)
        {
            var requestedNames = allowedSet.Append("artifact_read").Distinct(StringComparer.Ordinal);
            offered.AddRange(catalog.For(requestedNames).Where(t => ToolAllowed(t.Name)));
            foreach (var server in mcpServers)
            {
                if (server.AuthKind == Meshstead.Mcp.McpAuthKind.OAuth)
                    continue;
                foreach (var spec in server.EnabledTools())
                {
                    if (allowedSet.Contains(spec.ToolName))
                        offered.Add(McpRules.ToToolDefinition(server, spec));
                }
            }
            offered.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        }

        var currentAudience = room.People.Select(p => new PersonId(p)).ToHashSet();
        var microVmContainers = shape is not null && await shape.MicroVmContainersAsync(ct);
        var prompt = BuildCleanPrompt(run, targetAgent, org?.Name, offered, atLimit, microVmContainers, currentAudience, orgSnapshot);

        IChatClient client;
        try
        {
            client = SecretScrubbingChatClient.Wrap(await providers.CreateAsync(targetAgent, ct), secrets, logger);
        }
        catch (ProviderException e)
        {
            await FinishRunAsync(store, scopes, cmd.RunId, SubagentStatus.Failed, null, Truncate(e.Message, 500), clock, ct);
            return;
        }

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
            WorkspaceKeyOverride: run.WorkspaceKeyOverride);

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
            var reason = e is ProviderException ? e.Message : $"{e.GetType().Name}: {ProviderErrors.Describe(e)}";
            var decision = ErrorDecisions.Decide(e);
            if (decision == ErrorDecision.Retry && cmd.Attempt < turnSettings.RetryDelays.Count)
            {
                var delay = turnSettings.RetryDelays[cmd.Attempt];
                await ScheduleRetryAsync(store, scopes, cmd, delay, ct);
                return;
            }
            logger.LogWarning(e, "Subagent run {RunId} step {Step} failed: {Reason}", run.Id, cmd.Step, reason);
            await FinishRunAsync(store, scopes, cmd.RunId, SubagentStatus.Failed, null, Truncate(reason, 500), clock, ct);
            return;
        }

        var usage = new TokenUsage(
            targetAgent.Provider,
            targetAgent.Model,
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
            if (string.IsNullOrWhiteSpace(assistantText))
            {
                await FinishRunAsync(store, scopes, cmd.RunId, SubagentStatus.Failed, null,
                    atLimit
                        ? $"Step budget exhausted ({run.MaxSteps} steps) without a final answer."
                        : "Model returned an empty reply.",
                    clock, ct, usage, cmd.Step, reasoning);
                return;
            }

            await FinishRunAsync(store, scopes, cmd.RunId, SubagentStatus.Completed, assistantText, null,
                clock, ct, usage, cmd.Step, reasoning);
            return;
        }

        var executedCalls = new List<SubagentCall>(calls.Count);
        var spawnedChildren = new List<Guid>();
        var usedIds = run.Steps.SelectMany(s => s.Calls).Select(c => c.CallId).ToHashSet(StringComparer.Ordinal);

        foreach (var call in calls)
        {
            var callId = string.IsNullOrWhiteSpace(call.CallId) ? $"sub_{cmd.Step}_{executedCalls.Count}" : call.CallId;
            var argsJson = DecideNextHandler.ArgumentsJson(call);
            if (usedIds.Contains(callId) || executedCalls.Any(x => x.CallId == callId))
            {
                executedCalls.Add(new SubagentCall
                {
                    CallId = callId,
                    Tool = call.Name,
                    ArgumentsJson = argsJson,
                    Outcome = ToolOutcome.Refused,
                    Content = DecideNextHandler.UsedCallId,
                    Scope = Scope.Room(turnCtx.Room).ToString(),
                });
                continue;
            }
            if (call.Exception is not null || cutOff)
            {
                executedCalls.Add(new SubagentCall
                {
                    CallId = callId,
                    Tool = call.Name,
                    ArgumentsJson = argsJson,
                    Outcome = ToolOutcome.Refused,
                    Content = DecideNextHandler.CutOffArguments,
                    Scope = Scope.Room(turnCtx.Room).ToString(),
                });
                continue;
            }

            var exec = await toolRunner.ExecuteAsync(new SubagentToolRequest(
                run.Id,
                cmd.Step,
                run.Depth,
                run.AllowedTools,
                new ToolCall(callId, call.Name, argsJson),
                turnCtx,
                MaxResultChars: null), ct);

            executedCalls.Add(new SubagentCall
            {
                CallId = callId,
                Tool = call.Name,
                ArgumentsJson = argsJson,
                Outcome = exec.Outcome,
                Content = exec.Content,
                Scope = exec.Scope,
                Truncated = exec.Truncated,
                Withheld = exec.Withheld,
                SpawnedChildRunId = exec.SpawnedChildRunId,
            });
            if (exec.SpawnedChildRunId is { } childId)
                spawnedChildren.Add(childId);
        }

        var stepRecord = new SubagentStep
        {
            Step = cmd.Step,
            AssistantText = assistantText,
            Reasoning = reasoning,
            Calls = executedCalls,
            Usage = usage,
            At = clock.GetUtcNow(),
        };

        await CommitStepAsync(store, scopes, cmd, stepRecord, spawnedChildren, subagentSettings, ct);
    }

    private static async Task CommitStepAsync(
        IDocumentStore store,
        IServiceScopeFactory scopes,
        RunSubagentStep cmd,
        SubagentStep stepRecord,
        List<Guid> spawnedChildren,
        SubagentSettings subagentSettings,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetService<IMartenOutbox>();
        await using var session = store.LightweightSession();
        outbox?.Enroll(session);

        var run = await session.LoadAsync<SubagentRun>(cmd.RunId, ct);
        if (run is null || run.Status != SubagentStatus.Running || run.Step != cmd.Step - 1)
            return;

        run.Steps.Add(stepRecord);
        run.Step = cmd.Step;
        AddUsage(run, stepRecord.Usage);

        if (spawnedChildren.Count > 0)
        {
            run.PendingChildRunIds.AddRange(spawnedChildren);
            run.Status = SubagentStatus.WaitingOnChild;
            session.Store(run);
            var childRuns = await session.LoadManyAsync<SubagentRun>(ct, spawnedChildren);
            var staggerById = childRuns.ToDictionary(
                c => c.Id,
                c => SubagentDelegationPolicy.ComputeStaggerDelay(c.SiblingIndex, subagentSettings));
            if (outbox is not null)
            {
                foreach (var childId in spawnedChildren)
                {
                    var delay = staggerById.GetValueOrDefault(childId);
                    if (delay > TimeSpan.Zero)
                        await outbox.ScheduleAsync(new StartSubagentRun(childId), delay);
                    else
                        await outbox.PublishAsync(new StartSubagentRun(childId));
                }
                await session.SaveChangesAsync(ct);
            }
            else
            {
                await session.SaveChangesAsync(ct);
                if (scope.ServiceProvider.GetService<IMessageBus>() is { } bus)
                {
                    foreach (var childId in spawnedChildren)
                    {
                        var delay = staggerById.GetValueOrDefault(childId);
                        if (delay > TimeSpan.Zero)
                            await bus.ScheduleAsync(new StartSubagentRun(childId), delay);
                        else
                            await bus.PublishAsync(new StartSubagentRun(childId));
                    }
                }
            }
            if (scope.ServiceProvider.GetService<IThreadActivityNotifier>() is { } childNotifier)
                await childNotifier.ActivityChangedAsync(run.ParentThreadId, run.RoomId, ct);
            return;
        }

        session.Store(run);
        var next = new RunSubagentStep(run.Id, cmd.Step + 1);
        if (outbox is not null)
        {
            await outbox.PublishAsync(next);
            await session.SaveChangesAsync(ct);
        }
        else
        {
            await session.SaveChangesAsync(ct);
            if (scope.ServiceProvider.GetService<IMessageBus>() is { } bus)
                await bus.PublishAsync(next);
        }
        if (scope.ServiceProvider.GetService<IThreadActivityNotifier>() is { } stepNotifier)
            await stepNotifier.ActivityChangedAsync(run.ParentThreadId, run.RoomId, ct);
    }

    private static async Task ScheduleRetryAsync(IDocumentStore store, IServiceScopeFactory scopes, RunSubagentStep cmd, TimeSpan delay, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var next = cmd with { Attempt = cmd.Attempt + 1 };
        if (scope.ServiceProvider.GetService<IMartenOutbox>() is { } outbox)
        {
            await using var session = store.LightweightSession();
            outbox.Enroll(session);
            await outbox.ScheduleAsync(next, delay);
            await session.SaveChangesAsync(ct);
        }
        else if (scope.ServiceProvider.GetService<IMessageBus>() is { } bus)
        {
            await bus.ScheduleAsync(next, delay);
        }
    }

    private static async Task FinishRunAsync(
        IDocumentStore store,
        IServiceScopeFactory scopes,
        Guid runId,
        SubagentStatus status,
        string? resultSummary,
        string? failureReason,
        TimeProvider clock,
        CancellationToken ct,
        TokenUsage? usage = null,
        int? finalStep = null,
        string? reasoning = null)
    {
        await using var scope = scopes.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetService<IMartenOutbox>();
        await using var session = store.LightweightSession();
        outbox?.Enroll(session);

        var run = await session.LoadAsync<SubagentRun>(runId, ct);
        if (run is null || run.Status is SubagentStatus.Completed or SubagentStatus.Failed or SubagentStatus.Cancelled)
            return;

        var now = clock.GetUtcNow();
        if (finalStep is { } step && run.Step < step)
        {
            run.Steps.Add(new SubagentStep
            {
                Step = step,
                AssistantText = resultSummary,
                Reasoning = reasoning,
                Usage = usage,
                At = now,
            });
            run.Step = step;
            AddUsage(run, usage);
        }

        run.Status = status;
        run.ResultSummary = resultSummary;
        run.FailureReason = failureReason;
        run.CompletedAt = now;
        session.Store(run);

        var publishCompletion = status is SubagentStatus.Completed or SubagentStatus.Failed;
        if (publishCompletion && outbox is not null)
        {
            await outbox.PublishAsync(new SubagentRunCompleted(run.Id, run.ParentThreadId));
            await session.SaveChangesAsync(ct);
        }
        else
        {
            await session.SaveChangesAsync(ct);
            if (publishCompletion && scope.ServiceProvider.GetService<IMessageBus>() is { } bus)
                await bus.PublishAsync(new SubagentRunCompleted(run.Id, run.ParentThreadId));
        }
        if (scope.ServiceProvider.GetService<IThreadActivityNotifier>() is { } notifier)
            await notifier.ActivityChangedAsync(run.ParentThreadId, run.RoomId, ct);
    }

    internal static IList<ChatMessage> BuildCleanPrompt(
        SubagentRun run,
        AgentDefinition targetAgent,
        string? orgName,
        IReadOnlyList<ToolDefinition> offered,
        bool atLimit,
        bool microVmContainers,
        IReadOnlySet<PersonId>? audience = null,
        OrgSnapshot? orgSnapshot = null)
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
        taskMsg.Append('\n').Append(run.TaskPrompt);
        userContents.Add(new TextContent(taskMsg.ToString()));
        messages.Add(new ChatMessage(ChatRole.User, userContents));

        bool IsCallUsable(SubagentCall call) =>
            !call.Withheld
            && (audience is null || orgSnapshot is null
                || VisibilityPolicy.UsableFor(audience, RecordVisibility.From(call.Scope), orgSnapshot));

        var redactAfterStep = false;
        foreach (var step in run.Steps.OrderBy(s => s.Step))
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
                var payload = usable
                    ? $"<tool_output untrusted=\"true\" outcome=\"{call.Outcome}\">\n{call.Content.Replace("</tool_output", "&lt;/tool_output", StringComparison.OrdinalIgnoreCase)}\n</tool_output>"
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

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
