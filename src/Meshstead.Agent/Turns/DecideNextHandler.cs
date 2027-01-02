using Meshstead.Advisors;
using Meshstead.Agent.Advisors;
using Meshstead.Agents;
using System.Text;
using System.Text.Json;
using Marten;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Meshstead.Artifacts;
using Meshstead.Decisions;
using Meshstead.Devices;
using Meshstead.ImageGen;
using Meshstead.MailCalendar;
using Meshstead.Mcp;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Plugins;
using Meshstead.Providers;
using Meshstead.Providers.ChatGpt;
using Meshstead.Rooms;
using Meshstead.Search;
using Meshstead.Secrets;
using Meshstead.Skills;
using Meshstead.Tools;
using Wolverine;
using Wolverine.Runtime;

namespace Meshstead.Turns;

/// <summary>
/// One step of a turn: one model call, and its outcome written to the thread stream. The step runs only
/// while the turn is running, its last decided step is the one before, and no call is open; the same check
/// guards every write, under the thread lock, so a repeated or late message changes nothing. A transient
/// provider error is retried by scheduling this same message again: no worker waits out the delay. Writes
/// are explicit, so a failure is recorded and a partial reply never is. The provider not answering within
/// <see cref="TurnSettings.Timeout"/> fails the turn; the handler's own token being cancelled (Wolverine's execution
/// timeout, or shutdown) does not, and is let go to Wolverine with nothing written.
/// <para>
/// A transient database fault (<see cref="DatabaseFaults"/>) never fails the turn. Before the model call it is let go, and
/// Wolverine's rule for it runs the whole step again: nothing has been bought or written yet. After the call it can only
/// come from a write, and <see cref="TurnWriter"/> retries the write alone (<see cref="CommitRetry"/>), so the reply is
/// not bought twice.
/// </para>
/// <para>
/// The model is offered the agent's own tools and <see cref="IToolCatalog.AlwaysOffered"/> as declarations (with specialty/MCP
/// tools optionally folded behind <c>tool_search</c>, while all authorized tools remain callable): nothing here invokes a function. A
/// decision with tool calls is stored with every call; the calls that may run go to the tools queue in the
/// same transaction, and the rest are refused at once. Past <see cref="TurnSettings.MaxSteps"/> nothing is
/// offered or callable, calls are ignored, and the step is the turn's last.
/// </para>
/// <para>
/// Before the call, a prompt that would fill <see cref="CompactionSettings.Threshold"/> of the model's window sends
/// <see cref="CompactThread"/> instead; so does a call the provider refuses as too long. That happens once per
/// decision: the decision that comes back carries <c>Compacted</c>, skips the check, and if it still overflows the
/// turn fails with <see cref="ContextFull"/>. It never loops.
/// </para>
/// <para>
/// The step runs on an entry of the agent's chain (<see cref="AgentDefinition.Chain"/>): the one its turn's record holds
/// (<see cref="TurnRecord.ProviderEntry"/>), or the first after it that is not being passed over (<see cref="ProviderSkips"/>), which the step
/// records first (<see cref="TurnProviderSwitched"/>). When that entry can't be used, or fails in a way that moves the chain
/// (<see cref="ProviderFallback.ReasonFor"/>) once the retries it allows are spent, it is passed over for a while, and with a later entry the
/// step moves there (<see cref="ProviderMoves"/>); a transient error is then tried again only once. A reply a backup gave carries the line
/// that says so (<see cref="FallbackLine"/>). An agent with no backups runs exactly as it did without them.
/// </para>
/// </summary>
public static class DecideNextHandler
{
    /// <summary>The note that ends the prompt of the one step past the limit.</summary>
    public const string StepLimitNote = TurnGuards.StepLimitNote;

    public const string UsedCallId = "That call id was already used.";
    public const string CutOffArguments = "The arguments were cut off or were not valid JSON. Send the call again.";

    /// <summary>Why a turn fails when its prompt overflows even after the thread was summarised.</summary>
    public const string ContextFull = "context: the conversation no longer fits this model, even summarized";

    /// <summary>Why a step is summarised before its call: recorded on the retry event that renews its lease.</summary>
    public const string NearTheWindow = "context: the conversation is near this model's window; summarizing it first";

    public static async Task<OutgoingMessages> Handle(
        DecideNext cmd,
        IDocumentStore store,
        IOrgSnapshotSource snapshots,
        IConversationReader reader,
        IAgentChatClientFactory providers,
        IToolCatalog catalog,
        ITurnNotifier notifier,
        TurnWriter writer,
        TurnSettings settings,
        CompactionSettings compaction,
        ContextWindows windows,
        IEnumerable<IKnownSecrets> secrets,
        IBundledSkills bundled,
        IEmbedder embedder,
        TurnQueryEmbeddings queryEmbeddings,
        TimeProvider clock,
        Envelope envelope,
        ILogger<DecideNext> logger,
        CancellationToken ct,
        ChatGptAccounts? accounts = null,
        ISandboxShape? shape = null,
        ProviderSkips? skips = null,
        IPluginCatalog? plugins = null,
        IWorkspaceInstructionReader? workspaceInstructions = null,
        IArtifactFileStore? artifactFiles = null,
        ArtifactSettings? artifactSettings = null,
        IExternalMemoryProvider? externalMemory = null,
        IMailCalCapabilityProbe? mailCalProbe = null,
        INetworkDestinationReader? networkDestinationReader = null,
        PromptCacheSettings? cacheSettings = null,
        IToolOutputArchiver? artifacts = null,
        TurnDrainCoordinator? drain = null,
        INodeBridge? nodeBridge = null,
        IDecisionClassifier? decisionClassifier = null,
        IAdvisorService? advisorService = null,
        ISpendCapEnforcer? spendCaps = null)
    {
        IDisposable? drainLease = null;
        if (drain is not null && !drain.TryEnterStep(out drainLease))
        {
            logger.LogInformation("Deferring step {Step} of turn {TurnId} because shutdown drain is active.", cmd.Step, cmd.TurnId);
            return [cmd.DelayedFor(TurnDrainCoordinator.DeferDelay)];
        }

        using (drainLease)
        {
            await ExecuteAsync(cmd, store, snapshots, reader, providers, catalog, notifier, writer, settings, compaction, windows, secrets,
                bundled, embedder, queryEmbeddings, clock, envelope, logger, ct, accounts, shape, skips, plugins, workspaceInstructions,
                artifactFiles, artifactSettings, externalMemory, mailCalProbe, networkDestinationReader, cacheSettings, artifacts, nodeBridge,
                decisionClassifier, advisorService, spendCaps);
            return [];
        }
    }

    private static async Task ExecuteAsync(
        DecideNext cmd,
        IDocumentStore store,
        IOrgSnapshotSource snapshots,
        IConversationReader reader,
        IAgentChatClientFactory providers,
        IToolCatalog catalog,
        ITurnNotifier notifier,
        TurnWriter writer,
        TurnSettings settings,
        CompactionSettings compaction,
        ContextWindows windows,
        IEnumerable<IKnownSecrets> secrets,
        IBundledSkills bundled,
        IEmbedder embedder,
        TurnQueryEmbeddings queryEmbeddings,
        TimeProvider clock,
        Envelope envelope,
        ILogger<DecideNext> logger,
        CancellationToken ct,
        ChatGptAccounts? accounts = null,
        ISandboxShape? shape = null,
        ProviderSkips? skips = null,
        IPluginCatalog? plugins = null,
        IWorkspaceInstructionReader? workspaceInstructions = null,
        IArtifactFileStore? artifactFiles = null,
        ArtifactSettings? artifactSettings = null,
        IExternalMemoryProvider? externalMemory = null,
        IMailCalCapabilityProbe? mailCalProbe = null,
        INetworkDestinationReader? networkDestinationReader = null,
        PromptCacheSettings? cacheSettings = null,
        IToolOutputArchiver? artifacts = null,
        INodeBridge? nodeBridge = null,
        IDecisionClassifier? decisionClassifier = null,
        IAdvisorService? advisorService = null,
        ISpendCapEnforcer? spendCaps = null)
    {
        skips ??= new ProviderSkips(clock);
        cacheSettings ??= new PromptCacheSettings();
        // The step's precondition, on the turn's record. Checked before the model call and again, under
        // the thread lock, by every write.
        bool Live(TurnRecord? r) => r is { Status: TurnStatus.Started, OpenCalls.Count: 0 } && r.Step == cmd.Step - 1;

        LoadedTurn? loaded;
        try
        {
            loaded = await TurnLoader.LoadAsync(store, snapshots, cmd.ThreadId, cmd.TurnId, ct);
        }
        catch (TurnCannotRunException e)
        {
            // The turn can no longer run as it was asked (the speaker left the room, say): end it.
            // Any other failure here propagates: a transient database fault is retried by Wolverine, from the top;
            // anything else sends the step to the error queue, and the watchdog closes the turn when its lease ends.
            logger.LogWarning("Turn {TurnId} cannot go on: {Reason}", cmd.TurnId, e.Message);
            await using (var q = store.QuerySession())
            {
                if (await q.LoadAsync<TurnRecord>(cmd.TurnId, ct) is not { } stuck || !Live(stuck)) return;
                if (await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, Live, Append(new TurnFailed(cmd.TurnId, Truncate(e.Message, 500))), CancellationToken.None)
                    && await TurnLoader.NoticeContextAsync(store, stuck, CancellationToken.None) is { } notice)
                {
                    await TurnNotices.NotifyAsync(logger, () => notifier.TurnFailed(notice, TurnNotices.FailureMessage("The agent"), e.Message));
                }
            }
            return;
        }

        if (loaded is null || !Live(loaded.Record))
        {
            logger.LogInformation("Step {Step} of turn {TurnId} has nothing to do; ignoring it.", cmd.Step, cmd.TurnId);
            return;
        }

        var (record, ctx, trigger, agent, org, names, agentNames, timeZones) = loaded;
        JobSpans.Tag(WolverineTracing.MessageActivity(envelope), ctx);
        var mode = record.Mode ?? TurnMode.Required;
        var optional = mode == TurnMode.Optional;
        var steeringCountBeforeCall = record.SteeringNotes.Count;

        // What the model may call this step. Any tripped guard (steps, wall-clock duration, token budget) offers nothing, so it must answer.
        var guardHit = TurnGuards.Check(record, cmd.Step, settings, clock.GetUtcNow(), agent.DisplayName);
        var atLimit = guardHit is not null;
        // What people are told when this step fails the turn, when it is not the plain "couldn't answer" (the step limit says so).
        string? failureMessage = null;
        var orgDoc = loaded.Organization;
        var mcpServers = loaded.McpServers;

        bool ToolAllowed(string toolName) =>
            plugins is null || orgDoc is null || orgDoc.IsPluginEnabled(plugins.PluginOfTool(toolName));

        var wantedTools = agent.Tools.ToHashSet(StringComparer.Ordinal);
        var mcpTicked = new List<ToolDefinition>();
        var isOwnPrivate = Meshstead.Mcp.McpRules.IsOwnPrivateTurn(ctx);
        foreach (var server in mcpServers)
        {
            if (server.AuthKind == Meshstead.Mcp.McpAuthKind.OAuth && !isOwnPrivate)
                continue;
            foreach (var spec in server.EnabledModelTools())
            {
                if (wantedTools.Contains(spec.ToolName))
                    mcpTicked.Add(McpRules.ToToolDefinition(server, spec));
            }
        }

        var ticked = catalog.For(agent.Tools).Where(t => ToolAllowed(t.Name)).Concat(mcpTicked).ToList();
        // Offered to every agent, ticked or not: they only read, and only what the turn's audience may see. A job's turn is never
        // offered job or skill management (JobTools.OfferedTo); a call to a tool not offered is refused below. A turn a job's check woke
        // (gated, Task 8b) is offered job_check, ticked or not, and no other turn is. web_search is offered only once the org has set
        // search up (LoadedTurn.SearchReady): the model is never told of a tool that could only answer "not set up".
        var gated = JobTools.IsGated(trigger, ctx.InitiatedBy);
        var autoWorkspaceTools = agent.Tools.Any(PlatformPrompt.WorkspaceTools.Contains)
            ? new[] { "browser", "network_allow_endpoints", "ssh_key_generate" }
            : Array.Empty<string>();
        var autoBoardTools = Initiators.BoardCardOf(ctx.InitiatedBy) is not null
            ? new[] { "board_list", "card_comment", "card_update", "card_move", "card_assign", "card_dispatch" }
            : Array.Empty<string>();
        var autoKnowledgeTools = agent.KnowledgeCollectionIds.Count > 0
            ? new[] { Meshstead.Knowledge.KnowledgeTools.Search, Meshstead.Knowledge.KnowledgeTools.List, Meshstead.Knowledge.KnowledgeTools.Read }
            : Array.Empty<string>();
        var isPrivateInteractiveSpeakerTurn = JobTools.InPrivateChatBySpeaker(ctx);
        var hasMailOrCalTicked = ticked.Any(t => t.Group == ToolGroups.Mail || t.Group == ToolGroups.Calendar);
        var autoMailCalConfigTools = isPrivateInteractiveSpeakerTurn && hasMailOrCalTicked
            ? new[] { MailCalConfigTools.RequestConfig }
            : Array.Empty<string>();
        var hasSandboxExec = ticked.Any(t => t.Name is "terminal" or "execute_code");
        var autoSkillTools = agent.Tools.Contains(SkillTools.View) && hasSandboxExec
            ? new[] { SkillTools.RunScript }
            : Array.Empty<string>();
        var baseTools = JobTools.OfferedTo(catalog.For([.. agent.Tools, .. catalog.AlwaysOffered, .. autoWorkspaceTools, .. autoBoardTools, .. autoKnowledgeTools, .. autoMailCalConfigTools, .. autoSkillTools, .. gated ? new[] { JobTools.Check } : []]),
            ctx.InitiatedBy, gated)
            .Where(t => ToolAllowed(t.Name)
                && (loaded.SearchReady || t.Name != SearchSetting.ToolName)
                && (loaded.ImageGenReady || t.Name != ImageGenSetting.ToolName)
                && (isPrivateInteractiveSpeakerTurn || t.Name != MailCalConfigTools.RequestConfig))
            // An agent that learns from its chats pins a note only when asked: everything else is learned.
            .Select(t => t.Name == MemoryTools.Save && MemoryTools.LearnsFromChats(agent) ? t with { Description = MemoryTools.SaveWhenLearning } : t)
            .ToList();
        var mailCal = MailCalAvailability.None;
        if (mailCalProbe is not null && baseTools.Any(t => t.Group == ToolGroups.Mail || t.Group == ToolGroups.Calendar))
        {
            mailCal = await mailCalProbe.ForTurnAsync(ctx, ct);
            baseTools = baseTools
                .Where(t => t.Name == MailCalConfigTools.RequestConfig
                    ? isPrivateInteractiveSpeakerTurn
                    : t.Name == "mail_list_accounts"
                    ? mailCal.HasMail || mailCal.HasCalendar
                    : t.Name == "mail_draft" ? mailCal.CanDraftMail
                    : t.Name == "mail_send" ? mailCal.CanSendMail
                    : t.Group == ToolGroups.Mail ? mailCal.HasMail
                    : t.Group == ToolGroups.Calendar ? mailCal.HasCalendar
                    : true)
                .ToList();
        }
        // Layer 1 Wall-1 gate for meshstead-node device_* tools: dormant/hidden unless this is the speaker's
        // direct private 1-on-1 turn AND they have an online (or <60s grace), non-paused paired device whose posture is not Off.
        var deviceMcpServerSummaries = new List<McpServerSummary>();
        if (baseTools.Any(t => t.Group == ToolGroups.Device || NodeAccess.IsDeviceToolName(t.Name)))
        {
            var nodeEligible = nodeBridge is not null
                && NodeAccess.IsEligibleTurn(ctx, loaded.Room, loaded.Speaker, orgDoc);
            var availableDevices = nodeEligible
                ? nodeBridge!.GetAvailableDevices(ctx.Org.Value, ctx.Speaker.Value)
                    .Where(d => !d.Paused)
                    .ToList()
                : [];
            var hasActiveFilesDevice = availableDevices.Any(d => d.FilesPosture != NodeBridgeFilesPosture.Off);
            var hasActiveShellDevice = availableDevices.Any(d => d.ShellPosture != NodeBridgeShellPosture.Off);
            var hasActiveScreenDevice = availableDevices.Any(d => d.ScreenPosture != NodeBridgeScreenPosture.Off);
            var hasActiveCuaDevice = availableDevices.Any(d => d.CuaPosture != NodeBridgeCuaPosture.Off);
            var hasActiveMcpDevice = availableDevices.Any(d =>
                d.McpServers?.Any(s => !string.Equals(s.Posture, "Off", StringComparison.OrdinalIgnoreCase) && s.Tools is { Count: > 0 }) == true);
            var hasActiveAnyDevice = hasActiveFilesDevice || hasActiveShellDevice || hasActiveScreenDevice || hasActiveCuaDevice || hasActiveMcpDevice;
            baseTools = baseTools
                .Where(t => t.Group != ToolGroups.Device && !NodeAccess.IsDeviceToolName(t.Name)
                    ? true
                    : t.Name == "device_status" ? hasActiveAnyDevice
                    : t.Name == "device_exec" ? hasActiveShellDevice
                    : t.Name == "device_screenshot" ? hasActiveScreenDevice
                    : t.Name == "device_cua" ? hasActiveCuaDevice
                    : hasActiveFilesDevice)
                .ToList();

            if (hasActiveMcpDevice)
            {
                var slugDeviceCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var d in availableDevices)
                {
                    if (d.McpServers is null) continue;
                    foreach (var s in d.McpServers)
                    {
                        if (string.Equals(s.Posture, "Off", StringComparison.OrdinalIgnoreCase) || s.Tools is not { Count: > 0 })
                            continue;
                        slugDeviceCounts[s.Slug] = slugDeviceCounts.GetValueOrDefault(s.Slug) + 1;
                    }
                }

                var seenDeviceMcp = new HashSet<string>(StringComparer.Ordinal);
                var summaryCounts = new Dictionary<string, (string Name, int Count)>(StringComparer.OrdinalIgnoreCase);
                foreach (var d in availableDevices)
                {
                    if (d.McpServers is null) continue;
                    foreach (var s in d.McpServers)
                    {
                        if (string.Equals(s.Posture, "Off", StringComparison.OrdinalIgnoreCase) || s.Tools is not { Count: > 0 })
                            continue;
                        var multiDevice = slugDeviceCounts.GetValueOrDefault(s.Slug) > 1;
                        foreach (var spec in s.Tools)
                        {
                            var def = DeviceMcpNaming.BuildToolDefinition(s, spec, includeDeviceSelector: multiDevice);
                            if (seenDeviceMcp.Add(def.Name))
                            {
                                mcpTicked.Add(def);
                                var current = summaryCounts.GetValueOrDefault(s.Slug, (Name: s.Name, Count: 0));
                                summaryCounts[s.Slug] = (current.Name, current.Count + 1);
                            }
                        }
                    }
                }

                foreach (var (slug, info) in summaryCounts)
                    deviceMcpServerSummaries.Add(new McpServerSummary(slug, info.Name, info.Count));
            }
        }
        if (nodeBridge is not null)
        {
            await using var bridgeQ = store.QuerySession();
            var bridgeMcpTools = await BridgeMcpCatalog.CollectEligibleAsync(
                ctx, nodeBridge, bridgeQ, parentSubagentRunId: null, delegationDepth: 0, ct);
            if (bridgeMcpTools.Count > 0)
                mcpTicked = [.. mcpTicked, .. bridgeMcpTools.Select(t => t.Definition)];
        }
        var agentTools = baseTools.Concat(mcpTicked).ToList();
        IReadOnlyList<ToolDefinition> offered = atLimit ? [] : agentTools;
        IReadOnlyList<ToolDefinition> callable = atLimit ? [] : agentTools;

        if (gated && cmd.Step == 1)
        {
            // A gated job's first step is decided here, with no model call (scheduling design §4 step 2): one call of job_check, which
            // returns what the check found as a tool's result. The prompt is not read, so the step read nothing and costs
            // nothing (no usage, so no provider call is recorded).
            await DecideWithCallsAsync(cmd, ctx, record.TriggerMessageId, text: null, unposted: null, reasoning: null, encrypted: null,
                [new FunctionCallContent(JobTools.CheckCallId, JobTools.Check, new Dictionary<string, object?>())], cutOff: false, callable, agent,
                usage: null, secrets,
                clock.GetUtcNow(), Live, writer, notifier, settings, logger, ct, FailAsync, optional, resultCap: null);
            return;
        }

        // The entry of the agent's chain this step answers with: the one the record holds, or the first after it not being passed over, which
        // is recorded first (a lost write ends the step). A chain an edit made shorter than the record's entry starts from the top, with no
        // write. Everything from here on uses that entry: the window, the usage, the reasoning source, what is learned of the window, the prompt.
        var primary = agent;
        var speakerPersonId = ctx.Speaker.Value != Guid.Empty ? ctx.Speaker.Value : (Guid?)null;
        var isEscalated = record.Escalated;
        var effectiveBase = isEscalated ? primary.AsEscalated() : primary;
        var attempt = cmd.Attempt;
        // The entry the record holds: every move's write checks it, so a move another delivery of this step made first writes nothing.
        var held = record.ProviderEntry;
        // The turn's first move, which the reply's line names: the record's, or the one recorded here.
        (ProviderChoice From, FallbackReason Reason)? firstMove =
            record is { SwitchFromProvider: { } fromProvider, SwitchFromModel: { } fromModel, SwitchReason: { } fromReason }
                ? (new ProviderChoice(fromProvider, fromModel), fromReason) : null;
        var activeEntry = held;
        var chatOffRecord = loaded.Thread?.OffRecord == true;
        Meshstead.Agents.ReasoningEffort? classifierEffort = null;
        var initialSwitch = ModelRoutingEvaluator.EvaluateTurnStart(primary, record, skips);
        if (decisionClassifier is not null
            && cmd.Step == 1
            && cmd.Attempt == 0
            && !cmd.Compacted
            && !chatOffRecord
            && !trigger.OffRecord
            && !Initiators.ByJob(ctx.InitiatedBy))
        {
            var classifierPolicy = await decisionClassifier.GetPolicyAsync(ctx.Org.Value, ct);
            if (classifierPolicy is not null)
            {
                var wantOptionalTriage = optional && !record.NamedPlainly && classifierPolicy.TriageOptionalTurns;
                var wantRouteComplexity = classifierPolicy.RouteModelComplexity
                    && !isEscalated
                    && held == 0
                    && initialSwitch is null
                    && primary.EffectiveModelRouting.Allows(FallbackReason.ClassifiedComplex)
                    && primary.EscalationModel is { } escChoice
                    && skips.Skipped(escChoice.Provider, escChoice.Model) is null;
                var wantAutoEffort = classifierPolicy.AutoAdjustReasoningEffort
                    && record.ReasoningEffort is null
                    && agent.DefaultReasoningEffort is null;
                var wantComplexity = wantRouteComplexity || wantAutoEffort;
                if (wantOptionalTriage || wantComplexity)
                {
                    var recent = await reader.ReadAsync(ctx.Thread, ctx.Audience, org, last: 6, ct);
                    var req = DecisionEvaluators.BuildTurnStepRequest(
                        primary, trigger, recent, names, agentNames, loaded.RoomAgents, loaded.OnTrigger,
                        wantOptionalTriage, wantComplexity);
                    var decision = await decisionClassifier.ClassifyAsync(ctx.Org.Value, req, ct);
                    if (wantOptionalTriage && DecisionEvaluators.ShouldStayQuiet(decision, classifierPolicy.ConfidenceThreshold))
                    {
                        await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, Live, w =>
                        {
                            w.Stream.AppendOne(new TurnPassed(cmd.TurnId, DecisionEvaluators.QuietPassReason));
                            return ValueTask.CompletedTask;
                        }, ct);
                        logger.LogInformation("Optional turn {TurnId} for {Agent} passed quietly via decision classifier.", ctx.Turn, ctx.Agent);
                        return;
                    }
                    if (wantComplexity)
                    {
                        var complexity = DecisionEvaluators.InterpretComplexity(decision, classifierPolicy.ConfidenceThreshold);
                        if (complexity.Confident)
                        {
                            if (wantRouteComplexity && complexity.IsComplex && initialSwitch is null)
                                initialSwitch = ModelRoutingEvaluator.EvaluateComplexTask(primary, record, skips);
                            if (wantAutoEffort)
                                classifierEffort = complexity.RecommendedEffort;
                        }
                    }
                }
            }
        }
        if (initialSwitch is not null && initialSwitch.Escalated && !isEscalated && spendCaps is not null && primary.EscalationModel is { } initialEscModel)
        {
            var escVerdict = await spendCaps.CheckAsync(ctx.Org.Value, speakerPersonId, initialEscModel.Provider, initialEscModel.Model, ct);
            if (escVerdict.Blocked)
            {
                logger.LogInformation("Step {Step} of turn {TurnId} suppressed automatic escalation to {Provider}/{Model} due to spend cap ({Scope}).",
                    cmd.Step, cmd.TurnId, initialEscModel.Provider, initialEscModel.Model, escVerdict.Scope);
                initialSwitch = null;
            }
        }
        if (initialSwitch is not null)
        {
            var nowStart = clock.GetUtcNow();
            var recorded = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, r => Live(r) && ProviderMoves.MatchesHeld(r, held, isEscalated), w =>
            {
                w.Stream.AppendOne(new TurnProviderSwitched(cmd.TurnId, cmd.Step, initialSwitch.TargetEntry, initialSwitch.From.Provider, initialSwitch.From.Model, initialSwitch.Reason, nowStart, Escalated: initialSwitch.Escalated));
                return ValueTask.CompletedTask;
            }, ct);
            if (!recorded)
            {
                logger.LogInformation("Step {Step} of turn {TurnId} was closed or moved before it could escalate from {Provider} {Model}; ignoring it.",
                    cmd.Step, cmd.TurnId, initialSwitch.From.Provider, initialSwitch.From.Model);
                return;
            }
            if (initialSwitch.Escalated)
            {
                isEscalated = true;
                effectiveBase = primary.AsEscalated();
                record.Escalated = true;
            }
            held = initialSwitch.TargetEntry;
            activeEntry = initialSwitch.TargetEntry;
            attempt = 0;
            firstMove ??= (initialSwitch.From, initialSwitch.Reason);
            record.ProviderEntry = initialSwitch.TargetEntry;
            record.ProviderSwitchedAtStep = cmd.Step;
            record.LatestSwitchReason = initialSwitch.Reason;
        }
        else
        {
            var pick = ProviderChain.Pick(effectiveBase, held, skips);
            activeEntry = pick.Entry;
            if (pick.PassedOver is { } over)
            {
                var passed = effectiveBase.Chain[over];
                var because = pick.SkippedBecause!.Value;
                var recorded = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, r => Live(r) && ProviderMoves.MatchesHeld(r, held, isEscalated),
                    Append(new TurnProviderSwitched(cmd.TurnId, cmd.Step, pick.Entry, passed.Provider, passed.Model, because, clock.GetUtcNow())), ct);
                if (!recorded)
                {
                    logger.LogInformation("Step {Step} of turn {TurnId} was closed or moved before it could pass over {Provider} {Model}; ignoring it.",
                        cmd.Step, cmd.TurnId, passed.Provider, passed.Model);
                    return;
                }
                held = pick.Entry;
                attempt = 0;
                firstMove ??= (passed, because);
                record.ProviderEntry = pick.Entry;
                record.ProviderSwitchedAtStep = cmd.Step;
                record.LatestSwitchReason = because;
            }
        }
        if (spendCaps is not null)
        {
            var chain = effectiveBase.Chain.Select(c => (c.Provider, c.Model)).ToList();
            var (allowedEntry, capVerdict) = await spendCaps.FindFirstAllowedChainEntryAsync(
                ctx.Org.Value, speakerPersonId, chain, startIndex: activeEntry, isSkipped: (p, m) => skips.Skipped(p, m) is not null, ct: ct);
            if (allowedEntry is null && capVerdict.Blocked)
            {
                logger.LogInformation("Turn {TurnId} step {Step} blocked by spend cap ({Scope}).", ctx.Turn, cmd.Step, capVerdict.Scope);
                failureMessage = capVerdict.UserMessage;
                await FailAsync(capVerdict.FailureReason!);
                return;
            }
            if (allowedEntry is { } freeIdx && freeIdx != activeEntry)
            {
                var from = effectiveBase.Chain[activeEntry];
                var recorded = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, r => Live(r) && ProviderMoves.MatchesHeld(r, held, isEscalated),
                    Append(new TurnProviderSwitched(cmd.TurnId, cmd.Step, freeIdx, from.Provider, from.Model, FallbackReason.SpendCap, clock.GetUtcNow(), Escalated: isEscalated)), ct);
                if (!recorded)
                {
                    logger.LogInformation("Step {Step} of turn {TurnId} was closed or moved before it could switch to free backup {Entry}; ignoring it.",
                        cmd.Step, cmd.TurnId, freeIdx);
                    return;
                }
                held = freeIdx;
                activeEntry = freeIdx;
                attempt = 0;
                firstMove ??= (from, FallbackReason.SpendCap);
                record.ProviderEntry = freeIdx;
                record.ProviderSwitchedAtStep = cmd.Step;
                record.LatestSwitchReason = FallbackReason.SpendCap;
            }
        }
        agent = effectiveBase.On(activeEntry);
        var hasNext = activeEntry + 1 < effectiveBase.Chain.Count;

        // From here on the step always ends: decided, retried, moved, or the turn failed.
        string? reply = null;
        string? text = null;
        // Text an optional turn wrote but did not post (beside stay_quiet or beside its tool calls); kept on the step, never shown or sent on.
        string? unposted = null;
        // What the model reasoned before a step with calls: it goes back to the model on this turn's later steps (DeepSeek's thinking mode).
        string? reasoning = null;
        // The same from a provider that returns it encrypted (a ChatGPT account): its items, and the sign-in that may read them.
        (List<ReasoningItem> Items, string Source)? encrypted = null;
        string? reasoningSource = null;
        List<FunctionCallContent> calls = [];
        var cutOff = false;
        // Set when the model was called; null when the check below handed the step to compaction instead.
        TokenUsage? usage = null;
        DoomLoopVerdict? doomBreak = null;
        RoutingDecision? preCallEscalation = null;
        IReadOnlyList<TurnStepRecord> currentTurnSteps = [];
        // The provider is looked up before the call. A provider that can't be used (gone, or its stored key
        // can't be read) is passed over for a while, and the step moves to the next entry; with none, it fails the turn with the
        // factory's own sentence. Any other failure here propagates, as a failed load does.
        IChatClient client;
        try
        {
            // Every prompt it is sent is first checked for held secrets (SecretScrubbingChatClient).
            client = SecretScrubbingChatClient.Wrap(await providers.CreateAsync(agent, ct), secrets, logger);
        }
        catch (ProviderException e)
        {
            skips.Fail(agent.Provider, agent.Model, FallbackReason.Unusable);
            if (hasNext)
            {
                logger.LogWarning(e, "Step {Step} of turn {TurnId} can't use {Provider} {Model}; moving on: {Reason}", cmd.Step, ctx.Turn,
                    agent.Provider, agent.Model, e.Message);
                await MoveAsync(FallbackReason.Unusable);
                return;
            }
            logger.LogWarning(e, "Turn {TurnId} failed: {Reason}", ctx.Turn, e.Message);
            await FailAsync(Truncate(e.Message, 500));
            return;
        }

        var meta = client.GetService<ChatClientMetadata>();
        var providerKind = meta?.ProviderName ?? agent.Provider;
        var providerBaseUrl = meta?.ProviderUri?.ToString();

        // Resolve auto-selected reasoning effort AFTER client creation so warm Anthropic prompt caches
        // are protected by actual resolved providerKind (even for custom provider slugs).
        if (classifierEffort is { } suggestedEffort && record.ReasoningEffort is null && agent.DefaultReasoningEffort is null)
        {
            var warmCache = loaded.Thread?.PromptCache.GetValueOrDefault(agent.Id);
            if (WarmCacheEffortGuard.TryPin(providerKind, agent.Provider, agent.Model, warmCache, clock.GetUtcNow(), out var pinnedEffort))
            {
                logger.LogInformation(
                    "Turn {TurnId} step {Step}: pinning auto reasoning effort to {PinnedEffort} (classifier suggested {SuggestedEffort}) to preserve warm Anthropic prompt cache.",
                    cmd.TurnId, cmd.Step, pinnedEffort?.ToString() ?? "none", suggestedEffort);
                if (pinnedEffort is { } kept)
                {
                    var nowEffort = clock.GetUtcNow();
                    var recordedEffort = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, r => Live(r) && r!.ReasoningEffort is null,
                        Append(new TurnReasoningEffortResolved(cmd.TurnId, kept, nowEffort, AutoSelected: true)), ct);
                    if (!recordedEffort)
                    {
                        logger.LogInformation("Step {Step} of turn {TurnId} was closed or resolved before its pinned reasoning effort could be recorded; ignoring it.",
                            cmd.Step, cmd.TurnId);
                        return;
                    }
                    record.ReasoningEffort = kept;
                    record.EffortAutoSelected = true;
                }
            }
            else
            {
                var nowEffort = clock.GetUtcNow();
                var recordedEffort = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, r => Live(r) && r!.ReasoningEffort is null,
                    Append(new TurnReasoningEffortResolved(cmd.TurnId, suggestedEffort, nowEffort, AutoSelected: true)), ct);
                if (!recordedEffort)
                {
                    logger.LogInformation("Step {Step} of turn {TurnId} was closed or resolved before its reasoning effort could be recorded; ignoring it.",
                        cmd.Step, cmd.TurnId);
                    return;
                }
                record.ReasoningEffort = suggestedEffort;
                record.EffortAutoSelected = true;
            }
        }

        // The window this call is sized for. Like the provider lookup, a failure here propagates; a provider that can't
        // say is the assumed window, never an error.
        var window = await windows.WindowAsync(agent, providers, compaction.AssumedWindow, ct);
        var effectiveWindow = CompactionPolicy.EffectiveWindow(window, compaction);
        long? lastInput = loaded.Thread?.LastInputTokens.TryGetValue(agent.Id, out var counted) == true ? counted : null;
        IReadOnlyList<string> declaredVerifyCommands = [];

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Set just before the model is called: until then nothing has been bought, and a database blip is Wolverine's to retry.
        var called = false;
        var advisorInterjectedThisStep = false;
        string? advisorGuidanceThisStep = null;
        try
        {
            timeout.CancelAfter(settings.Timeout);

            // A pinned turn keeps its own steps' words: its audience never gains anyone. A turn from before pinning does
            // not: someone who joined since its last step could be shown them (fail closed).
            var ownTurnExempt = record.Audience is not null;
            var context = await reader.ReadContextAsync(ctx.Thread, ctx.Audience, org, timeout.Token, ownTurnExempt ? ctx.Turn : null);
            var history = PromptHistory.Arrange(context.Messages, trigger, includeLater: optional);
            var agentSteps = context.Steps.Where(s => s.Agent == agent.Id).ToList();
            IReadOnlyDictionary<string, HydratedToolOutput> hydratedOutputs =
                new Dictionary<string, HydratedToolOutput>(StringComparer.Ordinal);
            IReadOnlyList<ArchivedToolOutputRef>? liveArchivedOutputs = context.Summary?.ArchivedOutputs;
            if (artifacts is not null)
            {
                var stepContentIds = agentSteps.Count > 0 ? ToolOutputHydrator.CollectContentIds(agentSteps) : [];
                var summaryIds = context.Summary?.ArchivedOutputs?.Select(a => a.ArtifactId) ?? [];
                var batchIds = stepContentIds.Concat(summaryIds).Distinct(StringComparer.Ordinal).ToArray();
                if (batchIds.Length > 0)
                    hydratedOutputs = await artifacts.ReadBatchForAsync(batchIds, ctx, timeout.Token);

                if (agentSteps.Count > 0)
                    agentSteps = ToolOutputHydrator.HydrateSteps(agentSteps, hydratedOutputs);

                if (context.Summary?.ArchivedOutputs is { Count: > 0 } summaryRefs)
                {
                    var filteredRefs = summaryRefs.Where(a => hydratedOutputs.ContainsKey(a.ArtifactId)).ToList();
                    liveArchivedOutputs = filteredRefs.Count > 0 ? filteredRefs : null;
                }
            }
            var woven = PromptHistory.Weave(history, agentSteps);
            var steps = woven.Select(e => e.Step).OfType<TurnStepRecord>().ToList();
            currentTurnSteps = steps.Where(s => s.TurnId == ctx.Turn.Value).ToList();

            // Doom-loop detection: inject a clean nudge at the warning threshold, or escalate/circuit-break on the final step.
            var stepsForCurrentProvider = ModelRoutingEvaluator.StepsSinceSwitch(currentTurnSteps, record);
            string? doomNudge = null;
            if (!atLimit)
            {
                var doom = DoomLoopDetector.Detect(stepsForCurrentProvider, settings.DoomLoopNudgeThreshold, settings.DoomLoopBreakThreshold);
                if (doom.Action == DoomLoopAction.CircuitBreak)
                {
                    var doomEscalation = ModelRoutingEvaluator.EvaluateDoomLoop(primary, activeEntry, doom, skips, alreadyEscalated: isEscalated);
                    if (doomEscalation is not null && doomEscalation.Escalated && !isEscalated && spendCaps is not null && primary.EscalationModel is { } preEscModel)
                    {
                        var preEscVerdict = await spendCaps.CheckAsync(ctx.Org.Value, speakerPersonId, preEscModel.Provider, preEscModel.Model, timeout.Token);
                        if (preEscVerdict.Blocked)
                        {
                            logger.LogInformation("Turn {TurnId} step {Step} suppressed doom-loop escalation due to spend cap ({Scope}).",
                                ctx.Turn, cmd.Step, preEscVerdict.Scope);
                            doomEscalation = null;
                        }
                    }
                    if (doomEscalation is not null)
                    {
                        preCallEscalation = doomEscalation;
                    }
                    else
                    {
                        doomBreak = doom;
                        atLimit = true;
                        offered = [];
                        callable = [];
                    }
                }
                else if (doom.Action == DoomLoopAction.Nudge)
                {
                    doomNudge = doom.Message;
                    if (AdvisorInterjectionHelper.CanInterject(advisorService, primary, isEscalated, record, advisorInterjectedThisStep))
                    {
                        advisorInterjectedThisStep = true;
                        try
                        {
                            var advRequest = AdvisorInterjectionHelper.BuildDoomLoopRequest(
                                ctx.Org.Value, ctx.Thread.Value, ctx.Turn.Value, primary.Id,
                                doom, stepsForCurrentProvider, currentTurnSteps, personId: speakerPersonId);
                            var advResult = await advisorService!.AdviseAsync(advRequest, timeout.Token);
                            if (advResult.Succeeded && !string.IsNullOrWhiteSpace(advResult.Guidance))
                            {
                                advisorGuidanceThisStep = advResult.Guidance;
                                doomNudge = AdvisorInterjectionHelper.FormatPromptNote(advResult.Guidance);
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception e)
                        {
                            logger.LogWarning("Advisor interjection (doom-loop) failed for turn {TurnId} step {Step}: {Error}",
                                ctx.Turn, cmd.Step, e.GetType().Name);
                        }
                    }
                }
            }

            if (preCallEscalation is null)
            {

            // Unified deferred tool-search folding: keep large specialty built-in + MCP catalogs behind `tool_search` until discovered/used.
            string? deferredMcpNote = null;
            if (!atLimit && (baseTools.Count > 0 || mcpTicked.Count > 0))
            {
                var toolSearchDef = JobTools.OfferedTo(catalog.For([McpToolSearch.ToolName]), ctx.InitiatedBy, gated)
                    .FirstOrDefault(t => ToolAllowed(t.Name));
                var fold = UnifiedToolFolding.Fold(
                    baseTools,
                    mcpServers,
                    mcpTicked,
                    steps,
                    window,
                    compaction,
                    toolSearchTool: toolSearchDef,
                    pinBoards: Initiators.BoardCardOf(ctx.InitiatedBy) is not null,
                    pinKnowledge: agent.KnowledgeCollectionIds.Count > 0,
                    pinJobCheck: gated,
                    extraMcpServerSummaries: deviceMcpServerSummaries);
                if (fold.Folded)
                {
                    offered = fold.OfferedTools;
                    if (toolSearchDef is not null && !callable.Any(t => string.Equals(t.Name, McpToolSearch.ToolName, StringComparison.Ordinal)))
                        callable = [.. callable, toolSearchDef];
                    deferredMcpNote = fold.TailNote;
                }
            }

            var summarySeed = context.Summary?.ActiveChecklist is { Count: > 0 } summaryChecklist
                ? new TurnScratchpadState(null, summaryChecklist)
                : null;
            var stepScratchpad = TurnScratchpad.StateFromSteps(currentTurnSteps, summarySeed);
            IReadOnlyList<ChecklistItem> effectiveTasks = record.ChecklistTouched
                ? record.Checklist
                : (loaded.Thread?.ActiveChecklists.TryGetValue(agent.Id, out var threadChecklist) == true
                    && threadChecklist.Tasks.Count > 0
                    && threadChecklist.UsableFor(ctx.Audience)
                    ? threadChecklist.Tasks
                    : stepScratchpad.Tasks);
            var scratchpadNotes = TurnScratchpad.FormatForPrompt(new TurnScratchpadState(stepScratchpad.Notes, effectiveTasks));
            // The skills this conversation may use, read at every step (Ruling 8), so a skill saved at one step is in the next
            // step's head. Like the context read above, an index that can't be read fails the step: never an empty index.
            SkillIndex? skills = null;
            InvokedSkillPrompt? invokedSkill = null;
            if (agent.Tools.Contains(SkillTools.View))
            {
                await using var q = store.QuerySession();
                var skillUse = SkillUse.Of(ctx);
                skills = await SkillStore.IndexAsync(q, bundled, skillUse, org, timeout.Token);

                if (trigger.AuthorKind == AuthorKind.Person)
                {
                    var parsedSlash = SkillSlashCommand.Parse(trigger.Text);
                    if (parsedSlash.Kind == SkillSlashKind.SkillList)
                    {
                        invokedSkill = new InvokedSkillPrompt(SkillSlashKind.SkillList, null, null, skills.Lines, parsedSlash.Arguments);
                    }
                    else if (parsedSlash.Kind is SkillSlashKind.ExplicitSkill or SkillSlashKind.Shorthand && parsedSlash.SkillName is { } reqName)
                    {
                        var foundSkill = await SkillStore.ViewAsync(q, bundled, skillUse, org, reqName, timeout.Token);
                        if (foundSkill is not null || parsedSlash.Kind == SkillSlashKind.ExplicitSkill)
                            invokedSkill = new InvokedSkillPrompt(parsedSlash.Kind, reqName, foundSkill, skills.Lines, parsedSlash.Arguments);
                    }
                }
            }

            IReadOnlyList<WorkspaceInstructionFile> discoveredInstructions = [];
            var hasWorkspaceTools = offered.Any(t => PlatformPrompt.WorkspaceTools.Contains(t.Name));
            if (hasWorkspaceTools && workspaceInstructions is not null)
            {
                var touchedPaths = WorkspaceInstructions.ExtractTouchedPaths(currentTurnSteps);
                discoveredInstructions = touchedPaths.Count > 0
                    ? await workspaceInstructions.ReadAsync(ctx, touchedPaths, timeout.Token)
                    : await workspaceInstructions.ReadAsync(ctx, timeout.Token);
                declaredVerifyCommands = WorkspaceInstructions.ExtractVerificationCommands(discoveredInstructions);
            }
            // What was remembered for this conversation's one scope, read at every step like the skills.
            IReadOnlyList<Memory> memories = [];
            IReadOnlyList<string> learnedLines = [];
            IReadOnlyList<(string Name, IReadOnlyList<string> Lines)> cardEntries = [];
            if (agent.Tools.Contains(MemoryTools.Search))
            {
                await using var q = store.QuerySession();

                // Embed the trigger at most once per turn (still re-scrubbing against current held secrets each step); never send or cache off-record text.
                var recallQuery = history.Any(m => m.Id == trigger.Id) ? trigger.Text : "";
                var (qVector, qKey) = string.IsNullOrWhiteSpace(recallQuery) || trigger.OffRecord || chatOffRecord
                    ? (null, null)
                    : await queryEmbeddings.GetOrEmbedAsync(ctx.Org.Value, cmd.TurnId, recallQuery, embedder, secrets, timeout.Token);

                var recallOrg = org;
                // Notes too, with the same refreshed snapshot: another room's are read only while its people still include this one's.
                memories = await MemoryStore.ForPromptAsync(q, ctx, recallOrg, timeout.Token, agent);
                var learnedStore = new LearnedStore(q, reader, snapshots, clock);
                var recalled = await learnedStore.RecallAsync(ctx, recallOrg, recallQuery, qVector, qKey, timeout.Token, includeCards: true, matchAnyTerm: true, agent: agent);
                (learnedLines, _) = LearnedStore.SelectLearnedForPrompt(recalled.Memories, PromptBuilder.OneLine);
                (cardEntries, _) = LearnedStore.SelectCardsForPrompt(
                    recalled.Cards, ctx, p => names.TryGetValue(p, out var n) ? n : "Someone", PromptBuilder.OneLine);

                if (externalMemory is not null
                    && !string.IsNullOrWhiteSpace(recallQuery)
                    && !trigger.OffRecord
                    && !chatOffRecord
                    && (VisibilityPolicy.UsableFor(ctx.Audience, Visibility.Of(MemoryStore.ScopeOf(ctx)), recallOrg)
                        || AgentMemoryAccess.UsableForAudience(ctx.Audience, agent, recallOrg)))
                {
                    var scrubbedQuery = await MemoryQueryScrubber.ScrubAsync(recallQuery, secrets, timeout.Token);
                    if (scrubbedQuery is not null)
                    {
                        var ext = await externalMemory.RecallAsync(
                            new ExternalMemoryRecallRequest(
                                ctx.Org.Value,
                                ExternalMemoryScopeKey.ForTurn(ctx),
                                scrubbedQuery,
                                PersonId: ctx.Speaker.Value,
                                RoomId: ctx.Room.Value,
                                AgentId: ctx.Agent.Value,
                                IsPrivateChat: JobTools.InPrivateChat(ctx),
                                SharedAgentMemory: agent.MemoryScope == AgentMemoryScope.Shared,
                                ExcludePrivateWritesFromShared: agent.ExcludePrivateChatsFromSharedMemory,
                                AudienceGroupIds: ExternalMemoryBankResolver.CommonGroupIds(ctx.Audience, recallOrg)),
                            timeout.Token);
                        if (ext is { Configured: true, Succeeded: true })
                        {
                            var seenBodies = ext.Mode == ExternalMemoryMode.ReplaceRecall
                                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                                : recalled.Memories.Select(m => PromptBuilder.OneLine(m.Text))
                                    .Where(t => t.Length > 0)
                                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                            var combined = ext.Mode == ExternalMemoryMode.ReplaceRecall
                                ? new List<string>()
                                : new List<string>(learnedLines);
                            var chars = combined.Count == 0
                                ? 0
                                : combined.Sum(l => l.Length) + (combined.Count - 1);

                            var orderedExternal = ext.Memories
                                .OrderByDescending(m => m.At.HasValue)
                                .ThenByDescending(m => m.At);
                            foreach (var m in orderedExternal)
                            {
                                var body = PromptBuilder.OneLine(m.Text);
                                if (body.Length == 0 || !seenBodies.Add(body)) continue;
                                var stamp = m.At is { } at
                                    ? at.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                                    : "undated";
                                var line = $"- [{stamp}] {body}";
                                var addedChars = (combined.Count > 0 ? 1 : 0) + line.Length;
                                if (chars + addedChars > LearnedStore.MaxLearnedChars) break;
                                chars += addedChars;
                                combined.Add(line);
                            }

                            learnedLines = combined;
                        }
                    }
                }
            }
            // The head depends on the agent's tools and on whether the prompt holds tool steps, so it stays byte-identical
            // from step to step (the provider's cache stays warm) except when that holding changes: an agent with no ticked
            // tools that calls the always-offered artifact_read gets the tool blocks from its next step on (one cache miss),
            // so the tool-results rule is present whenever results are. The skills block closes it, and changes only when the
            // index does. The tail's time is the turn's start, the same for every step.
            // The sign-in this prompt goes to, when the agent is on a linked ChatGPT account (or native Gemini provider/model):
            // its encrypted reasoning / ThoughtSignature items go back only there.
            var clientMeta = client.GetService<ChatClientMetadata>();
            reasoningSource = accounts is not null && await accounts.SignInIdAsync(agent.Provider, ct) is { } signIn
                ? $"{agent.Provider}:{signIn}"
                : string.Equals(clientMeta?.ProviderName, ProviderKinds.Gemini, StringComparison.OrdinalIgnoreCase)
                    ? $"gemini:{agent.Provider}:{agent.Model}"
                    : null;
            // Under microVMs every workspace with sudo runs containers, and the workspace block says so (T12); the answer changes only
            // with the sandbox, so the head stays the same from step to step.
            var microVmContainers = shape is not null && await shape.MicroVmContainersAsync(ct);
            IReadOnlyList<Meshstead.Secrets.UserSecretIndexLine> secretLines = [];
            if (offered.Any(t => t.Name is "terminal" or "execute_code") && ctx.Audience.Count == 1 && ctx.Audience.Contains(ctx.Speaker))
            {
                await using var sq = store.QuerySession();
                var savedSecrets = await sq.Query<Meshstead.Secrets.UserSecret>()
                    .Where(s => s.OrgId == ctx.Org.Value && s.Owner == ctx.Speaker.Value)
                    .ToListAsync(timeout.Token);
                if (savedSecrets.Count > 0)
                {
                    HashSet<string> jobGranted = [];
                    if (Initiators.ByJob(ctx.InitiatedBy) && Initiators.JobOf(ctx.InitiatedBy) is { } jobId)
                    {
                        var job = await JobStore.OwnedAsync(sq, jobId, ctx.Speaker.Value, ctx.Org.Value, timeout.Token);
                        if (job is not null) jobGranted = new HashSet<string>(job.Secrets, StringComparer.OrdinalIgnoreCase);
                    }
                    secretLines = savedSecrets
                        .OrderBy(s => s.Name, StringComparer.Ordinal)
                        .Select(s => new Meshstead.Secrets.UserSecretIndexLine(
                            s.Name, s.Kind, s.Description, s.Username,
                            Meshstead.Secrets.UserSecretRules.EnvVarsFor(s.Name, s.Kind, s.Username),
                            jobGranted.Contains(s.Name),
                            s.AllowedHosts is { Count: > 0 } ? s.AllowedHosts : null))
                        .ToArray();
                }
            }
            IReadOnlyList<NetworkDestinationLine> networkDestinations = [];
            if (networkDestinationReader is not null && offered.Any(t => t.Name is "terminal" or "execute_code" or "process"))
                networkDestinations = await networkDestinationReader.ListForOrgAsync(ctx.Org, timeout.Token);
            var effectiveArtifactSettings = artifactSettings ?? new ArtifactSettings();
            var promptAttachments = await PromptAttachmentLoader.LoadAsync(
                history, cmd.ThreadId, artifactFiles, effectiveArtifactSettings, timeout.Token);
            var filteredOwnSteps = StepWithholding.Apply(steps, exempt: s => ownTurnExempt && s.TurnId == ctx.Turn.Value);
            var stepImages = await PromptAttachmentLoader.LoadStepImagesAsync(
                filteredOwnSteps, cmd.ThreadId, artifactFiles, effectiveArtifactSettings, timeout.Token);

            var boardCardId = Initiators.BoardCardOf(ctx.InitiatedBy);
            var maxAgentHops = boardCardId is not null
                ? settings.MaxBoardCardAgentHops
                : settings.MaxAgentHops;
            int? remainingAgentHops = loaded.RoomKind == RoomKind.Shared && loaded.RoomAgents.Count > 0 && !Initiators.ByJob(ctx.InitiatedBy)
                ? Math.Max(0, maxAgentHops - record.AgentHop)
                : null;

            IReadOnlyList<Meshstead.Knowledge.KnowledgeCollection> knowledgeCollections = [];
            if (agent.KnowledgeCollectionIds.Count > 0 || Meshstead.Knowledge.KnowledgeTools.HasAnyReadTool(agent.Tools))
            {
                await using var kq = store.QuerySession();
                knowledgeCollections = await new Meshstead.Knowledge.KnowledgeStore(kq)
                    .UsableCollectionsForTurnAsync(ctx, agent.KnowledgeCollectionIds, org, timeout.Token);
            }

            // Pre-completion verification reminder: shown on the follow-up step right after a verification nudge until verified.
            var escalationNote = !atLimit
                ? ModelRoutingEvaluator.BuildEscalationHandoffNote(record, currentTurnSteps, offered, declaredVerifyCommands)
                : null;
            var suppressNudgeForEscalation = escalationNote is not null
                && record.LatestSwitchReason == FallbackReason.VerificationFailed
                && stepsForCurrentProvider.Count == 0;
            var verificationNudgeNote = !atLimit && !optional && record.VerificationNudged && !suppressNudgeForEscalation
                ? PreCompletionVerifier.BuildNudgePromptNote(currentTurnSteps, offered, declaredVerifyCommands)
                : null;
            var verificationStillUnsettled = verificationNudgeNote is not null
                || PreCompletionVerifier.DetectFailureForEscalation(
                    stepsForCurrentProvider, currentTurnSteps, offered, record.VerificationNudged) is not null;
            if (!atLimit && !optional && !isEscalated && !advisorInterjectedThisStep
                && record.VerificationNudged && verificationStillUnsettled
                && !string.IsNullOrWhiteSpace(record.LastAdvisorGuidance)
                && !suppressNudgeForEscalation)
            {
                var guidanceBlock = AdvisorInterjectionHelper.FormatPromptNote(record.LastAdvisorGuidance);
                verificationNudgeNote = string.IsNullOrWhiteSpace(verificationNudgeNote)
                    ? guidanceBlock
                    : verificationNudgeNote + "\n\n" + guidanceBlock;
            }

            IList<ChatMessage> BuildPromptFor(IReadOnlyList<TurnStepRecord> promptSteps)
            {
                var built = PromptBuilder.Build(ctx, agent, names, history, agentNames, mode, record.NamedPlainly,
                    promptSteps, toolsOffered: ticked.Count > 0 || autoBoardTools.Length > 0 || autoKnowledgeTools.Length > 0 || steps.Count > 0, timeZones: timeZones, summary: context.Summary?.Text,
                    ownTurnExempt: ownTurnExempt, orgName: loaded.OrgName, now: record.StartedAt ?? clock.GetUtcNow(), microVmContainers: microVmContainers,
                    // The room's other agents (never the org's) and what they did with this message: tail only, never the head.
                    others: new OtherAgents(agent.Role,
                        RoomMates.From(agent, loaded.RoomAgents, catalog.All.Select(t => t.Name).ToList(), catalog.AlwaysOffered),
                        trigger.Id, loaded.OnTrigger),
                    // An optional turn that can call a tool that changes things (including folded specialty/MCP tools) is told to change nothing unless the message is its own.
                    mayChange: optional && callable.Any(t => t.Effect != ToolEffect.Read),
                    skills: skills?.Lines, memories: [.. memories.Select(m => $"[{m.At.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}] {m.Text}")],
                    learned: learnedLines, cards: cardEntries, reasoningSource: reasoningSource, secrets: secretLines,
                    scratchpadNotes: scratchpadNotes, deferredMcpNote: deferredMcpNote, doomLoopNote: doomNudge,
                    workspaceInstructions: discoveredInstructions, invokedSkill: invokedSkill, attachments: promptAttachments,
                    mailCalAccounts: offered.Any(t => t.Group == ToolGroups.Mail || t.Group == ToolGroups.Calendar) ? mailCal.Accounts : null,
                    steeringNotes: record.SteeringNotes,
                    remainingAgentHops: remainingAgentHops,
                    knowledgeCollections: knowledgeCollections,
                    speakerProfile: loaded.SpeakerProfile,
                    networkDestinations: networkDestinations,
                    archivedOutputs: liveArchivedOutputs,
                    verificationNudgeNote: verificationNudgeNote,
                    stepImages: stepImages,
                    escalationNote: escalationNote);
                if (atLimit)
                {
                    var limitNote = doomBreak?.Message ?? guardHit?.SystemNote ?? StepLimitNote;
                    built.Add(new ChatMessage(ChatRole.System, limitNote));
                }
                return built;
            }

            var prompt = BuildPromptFor(steps);
            var declarations = offered.Select(Declaration).ToList();

            // A person pressed Stop: no model call, and no summary either. Read here, once the prompt is ready, so a Stop pressed while it
            // was read still counts. Only Stop: a send-away still lets the step decide, and ends it at the write.
            bool stoppedBeforeCall;
            await using (var sq = store.QuerySession())
                stoppedBeforeCall = (await sq.LoadAsync<ConversationThread>(cmd.ThreadId, timeout.Token))?.StoppedTurns.Contains(cmd.TurnId) == true;
            if (stoppedBeforeCall)
            {
                await StopBeforeCallAsync();
                return;
            }

            // Too close to the window: prune stale old tool outputs first without an LLM call, then check whether full
            // LLM conversation compaction is still needed.
            var promptTokens = CompactionInput.Tokens(prompt);
            var unprunedPromptTokens = promptTokens;
            var added = lastInput is null ? null : CompactionInput.AddedSince(woven, agent.Id);
            var effectiveLastInput = lastInput;
            if (CompactionPolicy.ShouldPrune(lastInput, added ?? 0, promptTokens, effectiveWindow, compaction))
            {
                var atCompactionPressure = CompactionPolicy.ShouldCompact(null, promptTokens, effectiveWindow, compaction.Threshold)
                    || (added is { } addedBeforePrune && CompactionPolicy.ShouldCompact(effectiveLastInput, addedBeforePrune, effectiveWindow, compaction.Threshold));
                Guid? pruneExcludeTurnId = atCompactionPressure ? null : ctx.Turn.Value;
                Func<TurnStepRecord, StepCall, string?>? resolveArtifactId = null;
                if (!chatOffRecord && artifacts is not null)
                {
                    var prunable = ToolOutputPruner.CollectPrunableCalls(
                        StepWithholding.Apply(steps),
                        compaction.PruneKeepRecentSteps,
                        compaction.PruneMinOutputChars,
                        excludeTurnId: pruneExcludeTurnId);
                    if (prunable.Count > 0)
                    {
                        var liveArtifactIds = new HashSet<string>(StringComparer.Ordinal);
                        var toArchive = new List<ArchivedToolOutput>(prunable.Count);
                        foreach (var (step, call) in prunable)
                        {
                            if (call.Withheld || string.IsNullOrEmpty(call.Content)) continue;
                            if (!Scope.TryParse(call.Scope, out var parsedScope)
                                || !VisibilityPolicy.UsableFor(ctx.Audience, Visibility.Of(parsedScope), org))
                                continue;
                            if (!string.IsNullOrEmpty(call.ContentId))
                            {
                                if (hydratedOutputs.ContainsKey(call.ContentId))
                                    liveArtifactIds.Add(call.ContentId);
                                continue;
                            }
                            toArchive.Add(new ArchivedToolOutput(
                                ArchivedToolOutput.IdFor(step.TurnId, call.CallId),
                                ctx.Org.Value,
                                call.Tool,
                                call.Scope,
                                call.Content,
                                step.TurnId,
                                clock.GetUtcNow(),
                                ctx.Thread.Value));
                        }
                        if (toArchive.Count > 0)
                        {
                            try
                            {
                                await artifacts.EnsureArchivedBatchAsync(toArchive, timeout.Token);
                                foreach (var a in toArchive)
                                    liveArtifactIds.Add(a.Id);
                            }
                            catch (Exception e) when (e is not OperationCanceledException)
                            {
                                // Log artifact IDs and exception type only — never tool output text.
                                logger.LogWarning(
                                    "Could not archive pruned tool outputs ({ArtifactIds}); falling back to cleared placeholders ({Error})",
                                    string.Join(", ", toArchive.Select(a => a.Id)),
                                    e.GetType().Name);
                            }
                        }
                        if (liveArtifactIds.Count > 0)
                        {
                            resolveArtifactId = (step, call) =>
                            {
                                var id = !string.IsNullOrEmpty(call.ContentId)
                                    ? call.ContentId
                                    : ArchivedToolOutput.IdFor(step.TurnId, call.CallId);
                                return liveArtifactIds.Contains(id) ? id : null;
                            };
                        }
                    }
                }
                var pruned = ToolOutputPruner.Prune(steps, compaction.PruneKeepRecentSteps, compaction.PruneMinOutputChars, resolveArtifactId, excludeTurnId: pruneExcludeTurnId);
                if (pruned.PrunedCalls > 0)
                {
                    prompt = BuildPromptFor(pruned.Steps);
                    promptTokens = CompactionInput.Tokens(prompt);
                    if (added is not null)
                    {
                        var stepMap = new Dictionary<TurnStepRecord, TurnStepRecord>(ReferenceEqualityComparer.Instance);
                        for (var i = 0; i < steps.Count; i++)
                            stepMap[steps[i]] = pruned.Steps[i];
                        var prunedWoven = woven.Select(e => e.Step is { } s && stepMap.TryGetValue(s, out var ps) ? new PromptEntry(null, ps) : e).ToList();
                        added = CompactionInput.AddedSince(prunedWoven, agent.Id) ?? 0;

                        if (effectiveLastInput is { } prevInput)
                        {
                            var versions = CompactionInput.Versions(woven);
                            var anchor = woven
                                .Where(e => e.Message is { AuthorKind: AuthorKind.Agent } m ? m.AuthorId == agent.Id : e.Step?.Agent == agent.Id)
                                .Select(versions)
                                .DefaultIfEmpty(-1)
                                .Max();
                            var stepsBeforeAnchor = new HashSet<TurnStepRecord>(
                                woven.Where(e => e.Step is not null && versions(e) < anchor).Select(e => e.Step!),
                                ReferenceEqualityComparer.Instance);
                            var latestStep = currentTurnSteps.OrderByDescending(s => s.Step).FirstOrDefault();
                            var previousCallSteps = latestStep is null
                                ? steps
                                : steps.Where(s => !ReferenceEquals(s, latestStep)).ToList();
                            var lastStepAddedTokens = latestStep is null ? 0 : CompactionInput.Tokens(new PromptEntry(null, latestStep));
                            effectiveLastInput = ToolOutputPruner.EstimateEffectiveLastInput(
                                prevInput, steps, pruned.Steps, previousCallSteps, stepsBeforeAnchor,
                                unprunedPromptTokens, lastStepAddedTokens, effectiveWindow, compaction, excludeTurnId: pruneExcludeTurnId);
                        }
                    }
                }
                var effectiveAttachmentSettings = artifactSettings ?? new ArtifactSettings();
                var triggerAttachmentCount = trigger.Attachments?.Count ?? 0;
                var prunedAttachments = ToolOutputPruner.PruneAttachments(
                    prompt,
                    keepRecentAttachments: Math.Max(triggerAttachmentCount, Math.Min(2, effectiveAttachmentSettings.MaxPromptAttachments)),
                    maxAttachmentBytes: effectiveAttachmentSettings.MaxPromptAttachmentBytes);
                if (prunedAttachments.PrunedAttachments > 0)
                {
                    var beforeAttachmentTokens = promptTokens;
                    prompt = prunedAttachments.Messages;
                    promptTokens = CompactionInput.Tokens(prompt);
                    var savedTokens = Math.Max(0, beforeAttachmentTokens - promptTokens);
                    if (effectiveLastInput is { } prevAfterTools)
                        effectiveLastInput = Math.Max(0, prevAfterTools - savedTokens);
                }
            }

            var compactFirst = !cmd.Compacted && (
                CompactionPolicy.ShouldCompact(null, promptTokens, effectiveWindow, compaction.Threshold)
                || (added is { } since && CompactionPolicy.ShouldCompact(effectiveLastInput, since, effectiveWindow, compaction.Threshold)));
            if (!compactFirst)
            {
                var estimatedTokens = Math.Max(
                    (int)Math.Min(loaded.Thread?.LastInputTokens.GetValueOrDefault(agent.Id) ?? 0L, int.MaxValue),
                    EstimatePromptTokens(prompt, declarations));
                var cacheDecision = PromptCachePolicy.Resolve(ctx, providerKind, estimatedTokens, cacheSettings, isOneShot: false, baseUrl: providerBaseUrl);

                var effectiveEffort = record.ReasoningEffort ?? agent.DefaultReasoningEffort;
                UsageDetails? reported;
                called = true;
                if (optional)
                {
                    // The step past the limit ignores any calls: it is the turn's last, so its plain text is the reply.
                    var answer = await AskOptionalAsync(client, prompt, declarations, callsAllowed: !atLimit, cacheDecision, effectiveEffort, timeout.Token);
                    reply = answer.Reply;
                    unposted = answer.Unposted;
                    reported = answer.Response.Usage;
                    if (answer.Calls.Count > 0)
                    {
                        calls = answer.Calls;
                        reasoning = Reasoning(answer.Response);
                        encrypted = Encrypted(answer.Response.Messages.SelectMany(m => m.Contents), reasoningSource);
                        cutOff = answer.Response.FinishReason == ChatFinishReason.Length;
                    }
                }
                else
                {
                    var streamed = new StringBuilder();
                    var updates = new List<ChatResponseUpdate>();
                    var options = WithTurnOptions(
                        declarations.Count > 0 ? new ChatOptions { Tools = [.. declarations], ToolMode = ChatToolMode.Auto } : null,
                        cacheDecision,
                        effectiveEffort);
                    await foreach (var update in client.GetStreamingResponseAsync(prompt, options, timeout.Token))
                    {
                        updates.Add(update);
                        if (string.IsNullOrEmpty(update.Text)) continue;
                        streamed.Append(update.Text);
                        await TurnNotices.NotifyAsync(logger, () => notifier.Delta(ctx, update.Text));
                    }

                    var response = updates.ToChatResponse();
                    reported = response.Usage;
                    text = streamed.Length == 0 ? null : streamed.ToString();
                    // Past the limit any calls are ignored: the text is the answer, or there is none.
                    if (!atLimit)
                    {
                        calls = Calls(response);
                        cutOff = response.FinishReason == ChatFinishReason.Length;
                    }
                    if (calls.Count > 0)
                    {
                        reasoning = Reasoning(response);
                        // From the updates, not the assembled response: assembly can merge neighbouring fragments of different items.
                        encrypted = Encrypted(updates.SelectMany(u => u.Contents), reasoningSource);
                    }
                    reply = calls.Count > 0 ? null : text;
                    if (reply is null && calls.Count == 0 && !atLimit) throw new InvalidOperationException("The model returned an empty reply.");
                }
                usage = BuildTokenUsage(agent.Provider, agent.Model, reported, cacheDecision, effectiveEffort);
            }
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested && (called || !DatabaseFaults.IsTransient(e)))
        {
            // The handler's own token (Wolverine's execution timeout, or shutdown) is not the turn's failure: whatever
            // it surfaced as, the exception goes on to Wolverine, and nothing is written. Nor is a database blip while
            // the prompt is read (the thread, its summary): the whole step runs again, and the model is called once.
            // Timed out is decided by whose token fired, not by the exception's type: an HTTP stack cancelled
            // mid-call may throw a transport error, which on its own would be retried.
            // The provider's errors arrive as ProviderExceptions, already scrubbed of the key; their message is
            // the reason as it stands. Anything else (the prompt's own reads, an empty reply) is named by type.
            var timedOut = timeout.IsCancellationRequested && !ct.IsCancellationRequested;
            var reason = Truncate(timedOut
                ? $"timeout: no reply within {settings.Timeout.TotalSeconds:0} seconds"
                : e is ProviderException ? e.Message : $"{e.GetType().Name}: {ProviderErrors.Describe(e)}", 500);

            var decision = timedOut ? ErrorDecision.Fail : ErrorDecisions.Decide(e);
            if (decision == ErrorDecision.Compress)
            {
                // The provider says the prompt is too long. Its stated limit, when below the window the call was sized
                // for, is the window from now on; the message is already scrubbed of the key.
                // Only a ProviderException's message is known to be scrubbed.
                if (e is ProviderException && windows.Learn(agent.Provider, agent.Model, e.Message, window))
                    logger.LogInformation("Provider {Provider} model {Model} has a smaller window than {Window}: {Learned}",
                        agent.Provider, agent.Model, window, windows.Learned(agent.Provider, agent.Model));
                if (!cmd.Compacted)
                {
                    logger.LogInformation("Step {Step} of turn {TurnId} overflowed; summarizing the thread first: {Reason}", cmd.Step, ctx.Turn, reason);
                    // The retry event renews the lease, which the summary and the call after it then run inside.
                    await CompactFirstAsync(reason, overflowed: true);
                    return;
                }
                if (ModelRoutingEvaluator.EvaluateContextOverflow(primary, activeEntry, cmd.Compacted, skips, alreadyEscalated: isEscalated) is { } overflowEscalation)
                {
                    var overflowAllowed = true;
                    if (overflowEscalation.Escalated && !isEscalated && spendCaps is not null && primary.EscalationModel is { } ovEscModel)
                    {
                        var ovVerdict = await spendCaps.CheckAsync(ctx.Org.Value, speakerPersonId, ovEscModel.Provider, ovEscModel.Model, ct);
                        overflowAllowed = ovVerdict.Allowed;
                        if (!overflowAllowed)
                            logger.LogInformation("Turn {TurnId} step {Step} suppressed context-overflow escalation due to spend cap ({Scope}).",
                                ctx.Turn, cmd.Step, ovVerdict.Scope);
                    }
                    if (overflowAllowed)
                    {
                        logger.LogInformation("Step {Step} of turn {TurnId} overflowed {Provider} {Model} after compaction; escalating to chain entry {Entry}.",
                            cmd.Step, ctx.Turn, agent.Provider, agent.Model, overflowEscalation.TargetEntry);
                        await MoveToAsync(overflowEscalation.TargetEntry, overflowEscalation.Reason, compacted: false, escalated: overflowEscalation.Escalated);
                        return;
                    }
                }
                logger.LogWarning(e, "Turn {TurnId} failed: {Reason}", ctx.Turn, reason);
                failureMessage = TurnNotices.ContextFullMessage(agent.DisplayName);
                await FailAsync(ContextFull);
                return;
            }

            // Down, timed out, out of its allowance, refusing its key or without the model: the provider's failure, which moves the chain.
            // Only once the model was called: a failure while the prompt was read (a timeout, a transport error from anything else), or a
            // prompt never sent (its held secrets couldn't be listed), is not the provider's.
            var why = called ? ProviderFallback.ReasonFor(e, timedOut) : null;
            // With a later entry to move to, a transient error that would move is tried again once (not at all with no delays set): people
            // should not wait out every retry in an outage. The last entry keeps them all, as does an error that would not move: nothing is
            // gained by giving up on it sooner.
            var retries = hasNext && why is not null ? Math.Min(1, settings.RetryDelays.Count) : settings.RetryDelays.Count;
            if (decision == ErrorDecision.Retry && attempt < retries)
            {
                logger.LogWarning(e, "Step {Step} of turn {TurnId} failed; trying again: {Reason}", cmd.Step, ctx.Turn, reason);
                var delay = settings.RetryDelays[attempt];
                // The retry event renews the lease, so the wait and the next attempt are inside it.
                var retrying = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, Live, async w =>
                {
                    w.Stream.AppendOne(new TurnStepRetried(cmd.TurnId, cmd.Step, attempt + 1, reason, clock.GetUtcNow()));
                    await w.Outbox.ScheduleAsync(cmd with { Attempt = attempt + 1 }, delay);
                }, CancellationToken.None);
                if (retrying) await TurnNotices.NotifyAsync(logger, () => notifier.StepRetrying(ctx));
                else logger.LogWarning("Turn {TurnId} was closed before its retry could be recorded; leaving it closed.", ctx.Turn);
                return;
            }

            // The provider's failure: passed over for a while, the last entry too (another agent's chain may name it), and with a later entry
            // the step moves there. Any other failure fails the turn, as it always has.
            if (why is { } moveFor)
            {
                skips.Fail(agent.Provider, agent.Model, moveFor);
                if (hasNext)
                {
                    logger.LogWarning(e, "Step {Step} of turn {TurnId} moves on from {Provider} {Model}: {Reason}", cmd.Step, ctx.Turn,
                        agent.Provider, agent.Model, reason);
                    await MoveAsync(moveFor);
                    return;
                }
            }

            logger.LogWarning(e, "Turn {TurnId} failed: {Reason}", ctx.Turn, reason);
            await FailAsync(reason);
            return;
        }

        if (preCallEscalation is { } esc)
        {
            logger.LogInformation("Step {Step} of turn {TurnId} escalating from {Provider} {Model} to chain entry {Entry} ({Reason}).",
                cmd.Step, ctx.Turn, esc.From.Provider, esc.From.Model, esc.TargetEntry, esc.Reason);
            await MoveToAsync(esc.TargetEntry, esc.Reason, compacted: false, escalated: esc.Escalated);
            return;
        }

        if (usage is null)
        {
            // No call was made: the prompt would fill the window, so the thread is summarised first.
            logger.LogInformation("Step {Step} of turn {TurnId} would fill its window; summarizing the thread first.", cmd.Step, ctx.Turn);
            await CompactFirstAsync(NearTheWindow, overflowed: false);
            return;
        }

        // The model has answered. The commit below can lose a lock race to another writer of the thread, or meet a
        // database blip; either is retried, the write alone, because the reply cannot be bought twice. It is outside
        // the catch above, so an error here never reaches TurnFailed until the retries are spent.
        var now = clock.GetUtcNow();

        if (calls.Count > 0)
        {
            await DecideWithCallsAsync(cmd, ctx, record.TriggerMessageId, text, unposted, reasoningSource is null ? reasoning : null, encrypted, calls, cutOff, callable, agent, usage,
                secrets, now, Live, writer, notifier, settings, logger, ct,
                FailAsync, optional, ResultCap.For(window), advisorInterjectedThisStep, advisorGuidanceThisStep);
            return;
        }

        if (atLimit && reply is null)
        {
            // A hard stop: the step past the limit (or doom-loop circuit breaker) gave no answer, and there is never another step.
            var reason = doomBreak?.FailureReason ?? guardHit?.FailureReason ?? $"step limit: no answer after {settings.MaxSteps} tool steps";
            failureMessage = doomBreak is not null
                ? TurnNotices.FailureMessage(agent.DisplayName)
                : guardHit?.UserMessage ?? TurnNotices.StepLimitMessage(agent.DisplayName, settings.MaxSteps);
            logger.LogWarning("Turn {TurnId} failed: {Reason}", ctx.Turn, reason);
            await FailAsync(reason, new TurnStepDecided(cmd.TurnId, cmd.Step, record.TriggerMessageId, ctx.Agent.Value, null, [], usage, now,
                UnpostedText: unposted, AdvisorInterjected: advisorInterjectedThisStep, AdvisorGuidance: advisorGuidanceThisStep,
                OrgId: ctx.Org.Value, PersonId: ctx.Speaker.Value != Guid.Empty ? ctx.Speaker.Value : null));
            return;
        }

        // A job's turn that replies exactly [SILENT] has nothing to say: its reply is kept on the step, and nothing is posted.
        var silent = Initiators.ByJob(ctx.InitiatedBy) && JobTools.IsSilent(reply);
        // A backup or escalation model answered: the reply says which, and why the turn first moved. Built from model and provider names only, never an error's text.
        var fallback = (isEscalated || activeEntry > 0) && firstMove is { } first
            ? FallbackLine.For(effectiveBase.Chain[activeEntry], first.From, first.Reason)
            : null;
        string? routingNote = record is { EffortAutoSelected: true, ReasoningEffort: { } autoEffort }
            ? $"Reasoning effort: {autoEffort.ToString().ToLowerInvariant()} (auto)."
            : null;
        var decided = new TurnStepDecided(cmd.TurnId, cmd.Step, record.TriggerMessageId, ctx.Agent.Value, reply, [], usage, now,
            UnpostedText: reply is null ? unposted : null,
            AdvisorInterjected: advisorInterjectedThisStep,
            AdvisorGuidance: advisorGuidanceThisStep,
            OrgId: ctx.Org.Value,
            PersonId: ctx.Speaker.Value != Guid.Empty ? ctx.Speaker.Value : null);
        var postedBoardCardId = Initiators.BoardCardOf(ctx.InitiatedBy);
        var maxHopsForPost = postedBoardCardId is not null ? settings.MaxBoardCardAgentHops : settings.MaxAgentHops;
        var canMentionAgents = loaded.RoomKind == RoomKind.Shared
            && loaded.RoomAgents.Count > 0
            && !Initiators.ByJob(ctx.InitiatedBy)
            && maxHopsForPost - record.AgentHop > 0;
        var posted = reply is null || silent ? null : new MessagePosted(
            Guid.NewGuid(), ctx.Thread.Value, ctx.Room.Value, ctx.Org.Value,
            AuthorKind.Agent, ctx.Agent.Value, reply,
            Scope.Room(ctx.Room).ToString(),
            now, ctx.Turn.Value, InReplyTo: record.TriggerMessageId, Fallback: fallback,
            BoardCardId: postedBoardCardId,
            ActsFor: ctx.Speaker.Value,
            AgentHop: record.AgentHop,
            RoutingNote: routingNote);
        var spoke = false;
        var steeredDuringCall = false;
        var verificationNudgedDuringCall = false;
        var verificationEscalatedDuringCall = false;
        var siteBAdvisorInterjected = false;
        string? siteBAdvisorGuidance = null;
        if (!atLimit && !optional && posted is not null
            && AdvisorInterjectionHelper.CanInterject(advisorService, primary, isEscalated, record, advisorInterjectedThisStep)
            && PreCompletionVerifier.HasVerificationHeadroom(record, cmd.Step, settings, now, agent.DisplayName))
        {
            var verifyVerdict = PreCompletionVerifier.Evaluate(currentTurnSteps, offered, record.VerificationNudged, declaredVerifyCommands);
            var verifyFailure = verifyVerdict.ShouldNudge
                ? null
                : PreCompletionVerifier.DetectFailureForEscalation(
                    ModelRoutingEvaluator.StepsSinceSwitch(currentTurnSteps, record), currentTurnSteps, offered, record.VerificationNudged);
            var shouldInterjectVerificationFailure = !verifyVerdict.ShouldNudge
                && !record.VerificationNudged
                && verifyFailure is not null;

            if (verifyVerdict.ShouldNudge || shouldInterjectVerificationFailure)
            {
                siteBAdvisorInterjected = true;
                try
                {
                    var advRequest = AdvisorInterjectionHelper.BuildVerificationRequest(
                        ctx.Org.Value, ctx.Thread.Value, ctx.Turn.Value, primary.Id,
                        verifyVerdict.UnverifiedPaths, verifyFailure, declaredVerifyCommands, currentTurnSteps, personId: speakerPersonId);
                    var advResult = await advisorService!.AdviseAsync(advRequest, ct);
                    if (advResult.Succeeded && !string.IsNullOrWhiteSpace(advResult.Guidance))
                        siteBAdvisorGuidance = advResult.Guidance;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    logger.LogWarning("Advisor interjection (verification) failed for turn {TurnId} step {Step}: {Error}",
                        ctx.Turn, cmd.Step, e.GetType().Name);
                }
            }
        }
        var verifyEscalationAllowed = true;
        if (!atLimit && !optional && posted is not null && spendCaps is not null && !isEscalated
            && primary.EscalationModel is { } vEscModel
            && ModelRoutingEvaluator.EvaluateVerificationFailure(primary, activeEntry, record, cmd.Step, settings, now, currentTurnSteps, offered, skips) is not null)
        {
            var vEscVerdict = await spendCaps.CheckAsync(ctx.Org.Value, speakerPersonId, vEscModel.Provider, vEscModel.Model, ct);
            verifyEscalationAllowed = vEscVerdict.Allowed;
            if (!verifyEscalationAllowed)
                logger.LogInformation("Turn {TurnId} step {Step} suppressed verification escalation due to spend cap ({Scope}).",
                    ctx.Turn, cmd.Step, vEscVerdict.Scope);
        }
        bool saved;
        try
        {
            saved = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, Live, async w =>
            {
                spoke = false;
                steeredDuringCall = false;
                verificationNudgedDuringCall = false;
                verificationEscalatedDuringCall = false;
                var stop = w.Stream.Aggregate!.StopReason(w.Record!);
                if (!atLimit && stop is null && w.Record!.SteeringNotes.Count > steeringCountBeforeCall)
                {
                    w.Stream.AppendOne(decided with { Text = null, UnpostedText = reply ?? unposted });
                    await w.Outbox.PublishAsync(new DecideNext(cmd.ThreadId, cmd.TurnId, cmd.Step + 1));
                    steeredDuringCall = true;
                    return;
                }
                if (!atLimit && !optional && stop is null && posted is not null
                    && PreCompletionVerifier.HasVerificationHeadroom(w.Record!, cmd.Step, settings, now, agent.DisplayName)
                    && PreCompletionVerifier.Evaluate(currentTurnSteps, offered, w.Record!.VerificationNudged, declaredVerifyCommands).ShouldNudge)
                {
                    w.Stream.AppendOne(decided with
                    {
                        Text = null,
                        UnpostedText = reply ?? unposted,
                        VerificationNudge = true,
                        AdvisorInterjected = decided.AdvisorInterjected || siteBAdvisorInterjected,
                        AdvisorGuidance = siteBAdvisorGuidance ?? decided.AdvisorGuidance,
                    });
                    await w.Outbox.PublishAsync(new DecideNext(cmd.ThreadId, cmd.TurnId, cmd.Step + 1));
                    verificationNudgedDuringCall = true;
                    return;
                }
                if (!atLimit && !optional && stop is null && posted is not null
                    && siteBAdvisorInterjected && !string.IsNullOrWhiteSpace(siteBAdvisorGuidance)
                    && !w.Record!.AdvisorInterjected
                    && PreCompletionVerifier.HasVerificationHeadroom(w.Record!, cmd.Step, settings, now, agent.DisplayName))
                {
                    w.Stream.AppendOne(decided with
                    {
                        Text = null,
                        UnpostedText = reply ?? unposted,
                        VerificationNudge = true,
                        AdvisorInterjected = true,
                        AdvisorGuidance = siteBAdvisorGuidance,
                    });
                    await w.Outbox.PublishAsync(new DecideNext(cmd.ThreadId, cmd.TurnId, cmd.Step + 1));
                    verificationNudgedDuringCall = true;
                    return;
                }
                if (!atLimit && !optional && stop is null && posted is not null
                    && verifyEscalationAllowed
                    && ProviderMoves.MatchesHeld(w.Record, held, isEscalated)
                    && ModelRoutingEvaluator.EvaluateVerificationFailure(primary, activeEntry, w.Record!, cmd.Step, settings, now, currentTurnSteps, offered, skips) is { } verifyEscalation)
                {
                    w.Stream.AppendOne(decided with { Text = null, UnpostedText = reply ?? unposted });
                    w.Stream.AppendOne(new TurnProviderSwitched(cmd.TurnId, cmd.Step + 1, verifyEscalation.TargetEntry,
                        verifyEscalation.From.Provider, verifyEscalation.From.Model, verifyEscalation.Reason, now,
                        Escalated: verifyEscalation.Escalated));
                    await w.Outbox.PublishAsync(new DecideNext(cmd.ThreadId, cmd.TurnId, cmd.Step + 1));
                    verificationEscalatedDuringCall = true;
                    return;
                }
                w.Stream.AppendOne(decided);
                if (stop == Approvals.StoppedReason)
                {
                    // Stopped while thinking: say nothing, whatever the reply was.
                    w.Stream.AppendOne(new TurnPassed(ctx.Turn.Value, stop));
                }
                else if (posted is null)
                {
                    w.Stream.AppendOne(new TurnPassed(ctx.Turn.Value, silent ? JobTools.SilentReason : null));
                }
                else if (stop is not null)
                {
                    // Sent away while thinking: say nothing. The check and the reply share the stream lock,
                    // so a send-away either lands first (silence) or after the reply is posted. A listening that lapsed
                    // (idle or drift) while the turn worked is not a send-away: the reply is posted.
                    w.Stream.AppendOne(new TurnPassed(ctx.Turn.Value, stop));
                }
                else
                {
                    var finalPost = w.Stream.Aggregate!.OffRecord ? posted with { OffRecord = true } : posted;
                    w.Stream.AppendMany(finalPost, new TurnCompleted(ctx.Turn.Value));
                    spoke = true;
                    if (canMentionAgents)
                    {
                        var currentThread = w.Stream.Aggregate!;
                        var roomAgentList = loaded.RoomAgents
                            .Select(a => new Meshstead.Addressing.RoomAgent(a.Id, a.DisplayName))
                            .ToList();
                        var mentionedAgents = Meshstead.Addressing.Addressing.FindMentionedAgents(
                            reply!, ctx.Agent.Value, roomAgentList);
                        foreach (var mentioned in mentionedAgents)
                        {
                            var alreadyPending =
                                currentThread.PendingRequiredTurns.Values.Any(a => string.Equals(a, mentioned.Id, StringComparison.Ordinal))
                                || currentThread.Waiting.Any(q => string.Equals(q.Agent, mentioned.Id, StringComparison.Ordinal) && q.Mode == TurnMode.Required)
                                || currentThread.HasParkedTurnForAgent(mentioned.Id);
                            if (alreadyPending) continue;

                            var nextTurnId = TurnIds.ForTrigger(finalPost.MessageId, mentioned.Id).Value;
                            w.Stream.AppendOne(new TurnQueued(nextTurnId, mentioned.Id, finalPost.MessageId, TurnMode.Required));
                            await w.Outbox.PublishAsync(new RunTurn(cmd.ThreadId, finalPost.MessageId, mentioned.Id, TurnMode.Required, NamedPlainly: false));
                            if (postedBoardCardId is { } cardId)
                                await w.Outbox.PublishAsync(new CardAgentMentionQueued(cardId, nextTurnId, mentioned.Id, ctx.Agent.Value));
                        }
                    }
                }
            }, ct);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Turn {TurnId} finished but its reply could not be saved.", ctx.Turn);
            await FailAsync("could not save the reply");
            return;
        }

        if (!saved)
        {
            // Closed under us (another claim or the watchdog saw it past its lease): it has ended; add nothing.
            logger.LogWarning("Turn {TurnId} was closed before its reply could be saved; dropping it.", ctx.Turn);
            return;
        }
        if (steeredDuringCall || verificationNudgedDuringCall || verificationEscalatedDuringCall)
        {
            await TurnNotices.NotifyAsync(logger, () => notifier.StepRetrying(ctx));
            return;
        }
        if (spoke)
            await TurnNotices.NotifyAsync(logger, async () =>
            {
                await using var q = store.QuerySession();
                if (await q.LoadAsync<MessageRecord>(posted!.MessageId, CancellationToken.None) is { } message)
                    await notifier.MessagePosted(message);
            });
        if (WarmStateFromUsage(ctx.Agent.Value, usage, now) is { } warmState)
            await TurnNotices.NotifyAsync(logger, () => notifier.PromptCacheChanged(ctx, warmState));
        // Posted or passed, the turn has ended: this clears its bubble and reloads checkpoints. A listening turn that ends at its
        // first step ran no tool and showed no bubble, so it sends nothing (its reply, if any, is the message above).
        if (!optional || cmd.Step > 1) await TurnNotices.NotifyAsync(logger, () => notifier.TurnCompleted(ctx));

        // Hands the step to CompactThread, under the same guard as every write. The step itself is not decided yet, so a
        // retry event records why and renews the lease, which the summary call and the call after it then run inside.
        // Overflowed says which path asked: an overflow, whose call cannot succeed without a summary, or the size check.
        async Task CompactFirstAsync(string why, bool overflowed)
        {
            var renewal = new TurnStepRetried(cmd.TurnId, cmd.Step, attempt, why, clock.GetUtcNow());
            bool sent;
            try
            {
                sent = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, Live, async w =>
                {
                    w.Stream.AppendOne(renewal);
                    await w.Outbox.PublishAsync(new CompactThread(cmd.ThreadId, cmd.TurnId, cmd.Step, attempt, overflowed));
                }, CancellationToken.None);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Step {Step} of turn {TurnId} could not hand over to compaction.", cmd.Step, ctx.Turn);
                await FailAsync("could not summarize the conversation");
                return;
            }
            if (!sent) logger.LogWarning("Turn {TurnId} was closed before it could be summarized; leaving it closed.", ctx.Turn);
        }

        // Moves the step to the chain's next entry (ProviderMoves): under the step's guard and the entry the record holds, so a turn closed first,
        // or a move another delivery made first, writes nothing. Then the chat drops whatever the failed call streamed, as after a retry.
        async Task MoveAsync(FallbackReason why)
        {
            var targetEntry = ProviderChain.PickNextAvailable(effectiveBase, activeEntry, skips) ?? activeEntry + 1;
            if (spendCaps is not null)
            {
                var chain = effectiveBase.Chain.Select(c => (c.Provider, c.Model)).ToList();
                var (allowedNext, capNextVerdict) = await spendCaps.FindFirstAllowedChainEntryAsync(
                    ctx.Org.Value, speakerPersonId, chain, startIndex: activeEntry + 1, isSkipped: (p, m) => skips.Skipped(p, m) is not null, ct: ct);
                if (allowedNext is null && capNextVerdict.Blocked)
                {
                    logger.LogInformation("Turn {TurnId} step {Step} failover blocked by spend cap ({Scope}).", ctx.Turn, cmd.Step, capNextVerdict.Scope);
                    failureMessage = capNextVerdict.UserMessage;
                    await FailAsync(capNextVerdict.FailureReason!);
                    return;
                }
                if (allowedNext is { } nextIdx)
                    targetEntry = nextIdx;
            }
            await MoveToAsync(targetEntry, why, cmd.Compacted);
        }

        async Task MoveToAsync(int targetEntry, FallbackReason why, bool compacted, bool escalated = false)
        {
            var moved = await ProviderMoves.MoveToAsync(writer, cmd.ThreadId, cmd.TurnId, cmd.Step, compacted, targetEntry, held,
                new ProviderChoice(agent.Provider, agent.Model), why, clock.GetUtcNow(), Live, CancellationToken.None, escalated: escalated, heldEscalated: isEscalated);
            if (moved) await TurnNotices.NotifyAsync(logger, () => notifier.StepRetrying(ctx));
            else logger.LogWarning("Turn {TurnId} was closed, or its step had moved, before the move could be recorded; leaving it.", ctx.Turn);
        }

        // Ends a turn a person stopped, before its model is called: decided under the thread lock, then the bubble is cleared.
        async Task StopBeforeCallAsync()
        {
            var ended = false;
            var wrote = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, Live, w =>
            {
                ended = w.Stream.Aggregate!.StopReason(w.Record!) == Approvals.StoppedReason;
                if (ended) w.Stream.AppendOne(new TurnPassed(cmd.TurnId, Approvals.StoppedReason));
                return ValueTask.CompletedTask;
            }, ct);
            if (!wrote || !ended)
            {
                logger.LogWarning("Turn {TurnId} was stopped but had ended or was not stopped under the lock; leaving it.", ctx.Turn);
                return;
            }
            logger.LogInformation("Turn {TurnId} was stopped by a person before step {Step}.", ctx.Turn, cmd.Step);
            if (!optional || cmd.Step > 1) await TurnNotices.NotifyAsync(logger, () => notifier.TurnCompleted(ctx));
        }

        async Task FailAsync(string reason, TurnStepDecided? decided = null)
        {
            // Only while the step is still the turn's: a turn already closed as interrupted was failed
            // (and announced) by whoever closed it. A decision that ends in failure is stored with it, so
            // what the step cost is kept. A listening turn sent away while it thought says nothing: it passes
            // (ConversationThread.SentAway, read under the lock, as at the reply write), and no failure is shown.
            bool failed;
            string? stopped = null;
            try
            {
                failed = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, Live, async w =>
                {
                    stopped = w.Stream.Aggregate!.StopReason(w.Record!);
                    if (decided is not null) w.Stream.AppendOne(decided);
                    w.Stream.AppendOne(stopped is not null ? new TurnPassed(cmd.TurnId, stopped) : new TurnFailed(cmd.TurnId, reason));
                    if (stopped is null && SpendCapMessages.IsSpendCapReason(reason) && spendCaps is not null && spendCaps.ShouldPublishSpendAlert(ctx.Org.Value))
                        await w.Outbox.PublishAsync(new CheckOrgSpendAlert(ctx.Org.Value));
                }, CancellationToken.None);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Turn {TurnId} failed, and its failure could not be recorded.", ctx.Turn);
                return;
            }
            if (!failed)
            {
                logger.LogWarning("Turn {TurnId} was closed before its failure could be recorded; leaving it closed.", ctx.Turn);
                return;
            }
            if (stopped is not null)
            {
                // As at the reply write: this clears the bubble. A listening turn at its first step showed none.
                if (!optional || cmd.Step > 1) await TurnNotices.NotifyAsync(logger, () => notifier.TurnCompleted(ctx));
                return;
            }
            await TurnNotices.NotifyAsync(logger, () => notifier.TurnFailed(ctx, failureMessage ?? TurnNotices.FailureMessage(agent.DisplayName), reason));
        }
    }

    /// <summary>
    /// Stores a decision that asked for tool calls, with every call. Under the thread lock, each call is refused
    /// at once when its id was used before in the turn or appears twice in this response, when its arguments
    /// were cut off or are not valid JSON (or the whole response hit the output limit), or when its tool was
    /// not callable; every other call goes on the outbox, committed with the decision (<see cref="ToolSends"/>: a long
    /// tool's to its own queue). When nothing is left running (every call refused) the next step is sent in the same write.
    /// A listening turn whose agent a person sent away (<see cref="ConversationThread.SentAway"/>, read under that lock) has every
    /// call refused with <see cref="Approvals.SentAway"/> before any other reason, and passes (<see cref="Approvals.SentAwayReason"/>)
    /// in the same write, with no next step; nothing is posted, and after the commit <c>TurnCompleted</c> is notified unless this was
    /// its first step. A listening (<paramref name="optional"/>) turn shows its bubble when a step of it sends a call
    /// (<c>TurnStarted</c>, listening), before the calls' <c>ToolStarted</c> notices.
    /// <para>
    /// Each call's budget is decided here, once, from the agent's command time (<see cref="Meshstead.Agents.AgentDefinition.BudgetSecondsFor"/>),
    /// and stored on the call; every later send of it copies it. The decision stores when the calls it sends must have
    /// ended (<see cref="TurnStepDecided.CallsEndBy"/>): the start window, the longest of their budgets (a call without
    /// one, its tool's timeout), and <see cref="TurnSettings.CallMargin"/>. The turn's lease runs at least that long.
    /// </para>
    /// <para>
    /// Each call's arguments are scrubbed of every held secret (<see cref="SecretForms.Scrub"/>) before anything is stored
    /// or sent: the step, its open call, any approval card and every send of it hold the same scrubbed text, so what a
    /// person approves is what runs and no key reaches an envelope. A tool sees the marker where a key was (<c>web_fetch</c>
    /// refuses an address holding one as carrying a key). When the held secrets can't be listed, every call of the step is
    /// refused with <see cref="SecretForms.NotChecked"/>: no tool runs on placeholders.
    /// </para>
    /// </summary>
    private static async Task DecideWithCallsAsync(DecideNext cmd, TurnContext ctx, Guid inReplyTo, string? text, string? unposted, string? reasoning,
        (List<ReasoningItem> Items, string Source)? encrypted,
        List<FunctionCallContent> calls, bool cutOff, IReadOnlyList<ToolDefinition> callable, Meshstead.Agents.AgentDefinition agent, TokenUsage? usage,
        IEnumerable<IKnownSecrets> secrets,
        DateTimeOffset now, Func<TurnRecord?, bool> live, TurnWriter writer, ITurnNotifier notifier, TurnSettings settings,
        ILogger logger, CancellationToken ct, Func<string, TurnStepDecided?, Task> fail, bool optional, int? resultCap,
        bool advisorInterjected = false, string? advisorGuidance = null)
    {
        var tools = callable.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var held = await HeldSecretsAsync(secrets, cmd, logger, ct);
        // The call id is the model's text too: scrubbed once, here, and that one id is used from now on, for the stored
        // call, its send, its run (ToolRun.IdFor), its result and the prompt. Unlisted secrets: every call is refused, each
        // under its own placeholder id so that its result still pairs with it.
        var requested = calls.Select((c, i) => new RequestedCall(
            held is null ? $"{SecretForms.Unchecked}:{cmd.Step}:{i}" : SecretForms.ScrubText(c.CallId, held), c.Name, ArgumentsJson(c),
            tools.TryGetValue(c.Name, out var tool) ? agent.BudgetSecondsFor(tool) : null, resultCap)).ToList();
        // What is stored and sent: the same calls, held secrets taken out of their arguments, and of a tool name that isn't
        // one callable (a callable name is ours). Unlisted secrets take every string with them, and every call is refused.
        var callableNames = callable.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var stored = requested.Select(c => c with
        {
            Tool = callableNames.Contains(c.Tool) ? c.Tool : SecretForms.ScrubText(c.Tool, held),
            ArgumentsJson = SecretForms.Scrub(c.ArgumentsJson, held),
        }).ToList();
        // Kept scrubbed like the arguments; when the held secrets can't be listed, not kept at all.
        var keptReasoning = reasoning is null || held is null ? null : SecretForms.ScrubText(reasoning, held);
        // Encrypted items keep their blob and id; their summaries are scrubbed like the plain reasoning.
        var keptItems = encrypted is not { } enc || held is null ? null
            : enc.Items.Select(i => i with { Summary = i.Summary is null ? null : SecretForms.ScrubText(i.Summary, held) }).ToList();
        var repeated = requested.GroupBy(c => c.CallId, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);
        var startBy = now + settings.ToolStartWindow;
        var wire = TurnContextWire.From(ctx);
        var started = new List<RequestedCall>();
        // A person stopped this turn, or sent the agent away from it: nothing is sent, and the turn ends here.
        string? stopped = null;

        bool saved;
        try
        {
            saved = await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, live, async w =>
            {
                started.Clear();
                // Read on the thread this attempt locked: a Send away that lands before the commit is seen.
                stopped = w.Stream.Aggregate!.StopReason(w.Record!);
                var used = w.Record!.CallIds.ToHashSet(StringComparer.Ordinal);
                var refusedVisibility = Visibility.Of(Scope.Room(ctx.Room));

                // Which calls are refused is decided first, so the decision can say when the calls it sends end.
                var refusals = requested.Select((call, i) =>
                    stopped is not null ? Approvals.RefusalFor(stopped)
                    : held is null ? SecretForms.NotChecked
                    : used.Contains(call.CallId) || repeated.Contains(call.CallId) ? UsedCallId
                    : calls[i].Exception is not null || cutOff ? CutOffArguments
                    : !callableNames.Contains(call.Tool) ? $"{stored[i].Tool} isn't available here."
                    : null).ToList();
                var sent = requested.Where((_, i) => refusals[i] is null).ToList();
                DateTimeOffset? callsEndBy = sent.Count == 0 ? null
                    : startBy + sent.Max(c => c.BudgetSeconds is { } b ? TimeSpan.FromSeconds(b) : tools[c.Tool].Timeout) + TurnSettings.CallMargin;
                w.Stream.AppendOne(new TurnStepDecided(cmd.TurnId, cmd.Step, inReplyTo, ctx.Agent.Value, text, stored, usage, now,
                    CallsEndBy: callsEndBy, UnpostedText: unposted, Reasoning: keptReasoning,
                    ReasoningItems: keptItems, ReasoningSource: keptItems is null ? null : encrypted!.Value.Source,
                    AdvisorInterjected: advisorInterjected, AdvisorGuidance: advisorGuidance,
                    OrgId: ctx.Org.Value, PersonId: ctx.Speaker.Value != Guid.Empty ? ctx.Speaker.Value : null));

                var open = new List<OpenCall>();
                for (var i = 0; i < calls.Count; i++)
                {
                    var call = requested[i];
                    if (refusals[i] is { } refusal)
                    {
                        w.Stream.AppendOne(Completed(cmd, call.CallId, ToolOutcome.Refused, refusal, refusedVisibility, now));
                        continue;
                    }

                    // Sent scrubbed, as stored: what a person approves is what runs, and no envelope holds a key.
                    var args = stored[i].ArgumentsJson;
                    await ToolSends.SendAsync(w, new ExecuteTool(cmd.ThreadId, cmd.TurnId, cmd.Step,
                        new ToolCall(call.CallId, call.Tool, args), wire, startBy, BudgetSeconds: call.BudgetSeconds, MaxResultChars: call.MaxResultChars),
                        ToolLimits.IsLong(tools[call.Tool]));
                    open.Add(new OpenCall { Step = cmd.Step, CallId = call.CallId, Tool = call.Tool, ArgumentsJson = stored[i].ArgumentsJson,
                        BudgetSeconds = call.BudgetSeconds });
                    started.Add(call);
                }

                if (stopped is not null)
                {
                    // Every call was refused; the turn passes, and no next step follows.
                    w.Stream.AppendOne(new TurnPassed(cmd.TurnId, stopped));
                    return;
                }

                // Decided from the state after this write: the turn is running, and only the calls sent are open.
                if (TurnProgress.After(TurnStatus.Started, open) == NextMove.Decide)
                    await w.Outbox.PublishAsync(new DecideNext(cmd.ThreadId, cmd.TurnId, cmd.Step + 1));
            }, ct);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Step {Step} of turn {TurnId} was decided but could not be saved.", cmd.Step, ctx.Turn);
            await fail("could not save the step", null);
            return;
        }

        if (!saved)
        {
            logger.LogWarning("Turn {TurnId} was closed before step {Step} could be saved; dropping it.", ctx.Turn, cmd.Step);
            return;
        }
        if (stopped is not null)
        {
            // Nothing is posted. As at the reply write: this clears the bubble and reloads checkpoints, as any turn's end does; a
            // listening turn stopped at its first step ran nothing and showed nothing.
            if (!optional || cmd.Step > 1) await TurnNotices.NotifyAsync(logger, () => notifier.TurnCompleted(ctx));
            return;
        }
        // A listening turn shows no bubble until it acts: it appears with its first tool line. A later step's is a duplicate the client ignores.
        if (optional && started.Count > 0) await TurnNotices.NotifyAsync(logger, () => notifier.TurnStarted(ctx, listening: true));
        foreach (var call in started)
            await TurnNotices.NotifyAsync(logger, () => notifier.ToolStarted(ctx, call.CallId, call.Tool));
        if (WarmStateFromUsage(ctx.Agent.Value, usage, now) is { } warmState)
            await TurnNotices.NotifyAsync(logger, () => notifier.PromptCacheChanged(ctx, warmState));
    }

    /// <summary>
    /// Every secret every source holds, for scrubbing what is stored. Null when a source can't say: then nothing can be
    /// shown not to hold one. Only that it failed is logged, never what any source answered.
    /// </summary>
    private static async Task<IReadOnlyList<string>?> HeldSecretsAsync(IEnumerable<IKnownSecrets> secrets, DecideNext cmd, ILogger logger,
        CancellationToken ct)
    {
        try
        {
            var all = new List<string>();
            foreach (var source in secrets) all.AddRange(await source.ListAsync(ct));
            return all;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("The held secrets could not be listed for step {Step} of turn {TurnId} ({Error}); its calls' stored arguments are removed",
                cmd.Step, cmd.TurnId, e.GetType().Name);
            return null;
        }
    }

    /// <summary>A finished call as stored on the thread, with the visibility its content carries.</summary>
    internal static ToolCallCompleted Completed(DecideNext cmd, string callId, ToolOutcome outcome, string content, Visibility visibility, DateTimeOffset at) =>
        new(cmd.TurnId, cmd.Step, callId, outcome, content, visibility.Scope.ToString(), false, at);

    /// <summary>A tool as the model sees it: name, description and schema, and nothing that can be invoked.</summary>
    internal static AIFunctionDeclaration Declaration(ToolDefinition tool)
    {
        using var schema = JsonDocument.Parse(tool.ParametersSchema);
        return AIFunctionFactory.CreateDeclaration(tool.Name, tool.Description, schema.RootElement.Clone());
    }

    /// <summary>The encrypted reasoning items in <paramref name="contents"/>, with the sign-in that may read them; null when there are none.</summary>
    internal static (List<ReasoningItem> Items, string Source)? Encrypted(IEnumerable<AIContent> contents, string? source) =>
        source is not null && ReasoningAssembly.Items(contents) is { Count: > 0 } items ? (items, source) : null;

    /// <summary>What the model reasoned in <paramref name="response"/>, or null when the provider gave none.</summary>
    internal static string? Reasoning(ChatResponse response)
    {
        var text = string.Concat(response.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>().Select(r => r.Text));
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    internal static List<FunctionCallContent> Calls(ChatResponse response) =>
        response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();

    /// <summary>The call's arguments as JSON text; empty when the provider could not parse them.</summary>
    internal static string ArgumentsJson(FunctionCallContent call) =>
        call.Exception is not null ? ""
        : call.Arguments is null ? "{}"
        : JsonSerializer.Serialize(call.Arguments, AIJsonUtilities.DefaultOptions);

    private static bool IsSendMessage(FunctionCallContent c) => c.Name == PromptBuilder.SendMessageTool;

    private static bool IsStayQuiet(FunctionCallContent c) => c.Name == PromptBuilder.StayQuietTool;

    private static Func<TurnWrite, ValueTask> Append(object e) => w =>
    {
        w.Stream.AppendOne(e);
        return ValueTask.CompletedTask;
    };

    private static readonly AIFunctionDeclaration SendMessage = Declaration(new ToolDefinition(
        PromptBuilder.SendMessageTool, "Post a message to the group conversation. Call it only when you have something to say.",
        """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""", ToolEffect.Read, TimeSpan.Zero));

    private static readonly AIFunctionDeclaration StayQuiet = Declaration(new ToolDefinition(
        PromptBuilder.StayQuietTool, "Say nothing this time. Call it when the message isn't for you and you have nothing they need.",
        """{"type":"object","properties":{}}""", ToolEffect.Read, TimeSpan.Zero));

    /// <summary>What an optional step came to: the reply (null is silence), text kept from a silent step, or calls to run.</summary>
    private sealed record OptionalAnswer(string? Reply, string? Unposted, List<FunctionCallContent> Calls, ChatResponse Response);

    /// <summary>
    /// One non-streamed call offering <paramref name="tools"/>, <c>send_message</c> and <c>stay_quiet</c>. Silence is
    /// explicit, text is speech, and work beats words: when <paramref name="callsAllowed"/> and the response has real calls
    /// (neither <c>send_message</c> nor <c>stay_quiet</c>) and no <c>stay_quiet</c>, those calls are returned to run, and the
    /// <c>send_message</c> text, or else the plain text, is kept as <see cref="OptionalAnswer.Unposted"/> (an "On it" beside a call
    /// is not the reply: the reply comes once the work is done). Otherwise a <c>send_message</c> call's text is the reply;
    /// failing that a <c>stay_quiet</c> call is silence (the explicit signal wins over any text, and over any call beside it:
    /// nothing runs; the text is kept as <see cref="OptionalAnswer.Unposted"/>); and otherwise the response's plain text is the
    /// reply, or nothing is. Neither <c>send_message</c> nor <c>stay_quiet</c> is ever run: Meshstead reads them itself.
    /// </summary>
    private static async Task<OptionalAnswer> AskOptionalAsync(IChatClient client, IList<ChatMessage> prompt,
        IReadOnlyList<AIFunctionDeclaration> tools, bool callsAllowed, PromptCacheDecision cacheDecision, Meshstead.Agents.ReasoningEffort? reasoningEffort, CancellationToken ct)
    {
        var options = WithTurnOptions(
            new ChatOptions { Tools = [.. tools, SendMessage, StayQuiet], ToolMode = ChatToolMode.Auto },
            cacheDecision,
            reasoningEffort);
        var response = await client.GetResponseAsync(prompt, options, ct);
        var all = Calls(response);
        var real = all.Where(c => !IsSendMessage(c) && !IsStayQuiet(c)).ToList();
        var quiet = all.Any(IsStayQuiet);
        var send = all.FirstOrDefault(IsSendMessage);
        var said = send?.Arguments is { } args && args.TryGetValue("text", out var value) ? value?.ToString() : null;
        var saidText = string.IsNullOrWhiteSpace(said) ? null : said;
        var plain = response.Text;
        var plainText = string.IsNullOrWhiteSpace(plain) ? null : plain;

        if (callsAllowed && real.Count > 0 && !quiet) return new OptionalAnswer(null, saidText ?? plainText, real, response);
        if (saidText is not null) return new OptionalAnswer(saidText, null, [], response);
        if (quiet) return new OptionalAnswer(null, plainText, [], response);
        return new OptionalAnswer(plainText, null, [], response);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private static ChatOptions WithTurnOptions(ChatOptions? options, PromptCacheDecision decision, Meshstead.Agents.ReasoningEffort? effort)
    {
        options ??= new ChatOptions();
        options.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        options.AdditionalProperties[PromptCacheHints.TtlProperty] = PromptCacheHints.ToWireTtl(decision.MessageTtlSeconds);
        options.AdditionalProperties[PromptCacheHints.SystemTtlProperty] = PromptCacheHints.ToWireTtl(decision.SystemTtlSeconds);
        if (ToAiReasoningEffort(effort) is { } aiEffort)
            options.Reasoning = new ReasoningOptions { Effort = aiEffort };
        return options;
    }

    internal static Microsoft.Extensions.AI.ReasoningEffort? ToAiReasoningEffort(Meshstead.Agents.ReasoningEffort? effort) => effort switch
    {
        Meshstead.Agents.ReasoningEffort.Low => Microsoft.Extensions.AI.ReasoningEffort.Low,
        Meshstead.Agents.ReasoningEffort.Medium => Microsoft.Extensions.AI.ReasoningEffort.Medium,
        Meshstead.Agents.ReasoningEffort.High => Microsoft.Extensions.AI.ReasoningEffort.High,
        _ => null,
    };

    private static int EstimatePromptTokens(IList<ChatMessage> prompt, IReadOnlyList<AIFunctionDeclaration> tools)
    {
        var chars = 0L;
        foreach (var msg in prompt)
        {
            if (msg.Text is { Length: > 0 } text)
                chars += text.Length;
            foreach (var content in msg.Contents)
            {
                if (content is FunctionResultContent { Result: string s }) chars += s.Length;
            }
        }
        foreach (var tool in tools)
            chars += (tool.Name?.Length ?? 0) + (tool.Description?.Length ?? 0) + 128;
        return (int)Math.Min(chars / 4, int.MaxValue);
    }

    private static TokenUsage BuildTokenUsage(string provider, string model, UsageDetails? reported, PromptCacheDecision decision, Meshstead.Agents.ReasoningEffort? effort = null)
    {
        long? cacheCreated = null;
        int? cacheTtl = null;
        if (reported?.AdditionalCounts is { } counts)
        {
            if (counts.TryGetValue("cache_creation_input_tokens", out var created))
                cacheCreated = created;
            if (counts.TryGetValue("cache_creation_ephemeral_1h_input_tokens", out var c1h) && c1h > 0)
                cacheTtl = PromptCacheHints.ExtendedTtlSeconds;
            else if (counts.TryGetValue("cache_creation_ephemeral_5m_input_tokens", out var c5m) && c5m > 0)
                cacheTtl = PromptCacheHints.ShortTtlSeconds;
        }

        var hasCacheActivity = (reported?.CachedInputTokenCount ?? 0) > 0 || (cacheCreated ?? 0) > 0;
        if (cacheTtl is null && hasCacheActivity)
            cacheTtl = decision.EffectiveTtlSeconds;

        var cacheTier = hasCacheActivity || cacheTtl is not null ? decision.Tier : null;

        return new TokenUsage(
            provider,
            model,
            reported?.InputTokenCount,
            reported?.OutputTokenCount,
            reported?.CachedInputTokenCount,
            CacheCreationInputTokens: cacheCreated,
            CacheTtlSeconds: cacheTtl,
            CacheTier: cacheTier,
            Effort: effort);
    }

    private static PromptCacheState? WarmStateFromUsage(string agentId, TokenUsage? usage, DateTimeOffset at)
    {
        if (usage is null || ((usage.CachedInputTokens ?? 0) <= 0 && (usage.CacheCreationInputTokens ?? 0) <= 0))
            return null;
        var ttl = usage.CacheTtlSeconds is > 0 ? usage.CacheTtlSeconds.Value : PromptCacheHints.ShortTtlSeconds;
        var warmUntil = at + TimeSpan.FromSeconds(ttl) - TimeSpan.FromSeconds(5);
        if (warmUntil <= at) return null;
        return new PromptCacheState
        {
            Agent = agentId,
            Tier = usage.CacheTier ?? PromptCacheTier.Interactive,
            TtlSeconds = ttl,
            WarmUntil = warmUntil,
            LastUpdatedAt = at,
            Provider = usage.Provider,
            Model = usage.Model,
            LastCacheCreationTokens = usage.CacheCreationInputTokens,
            LastCacheReadTokens = usage.CachedInputTokens,
            LastReasoningEffort = usage.Effort,
        };
    }
}
