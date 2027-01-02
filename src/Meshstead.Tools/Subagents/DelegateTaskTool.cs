using System.Globalization;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Subagents;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;

namespace Meshstead.Tools.Subagents;

/// <summary>
/// Spawns an isolated child subagent turn with clean context, intersected toolsets
/// (child cannot exceed parent toolset), recursion depth guard, configurable step budget,
/// and durable Wolverine/Marten completion injection back into the parent turn/room.
/// </summary>
public sealed class DelegateTaskTool : ITool
{
    public const string Name = SubagentDelegationPolicy.DelegateTaskToolName;

    private const string Schema =
        """
        {
          "type": "object",
          "properties": {
            "task": { "type": "string", "minLength": 1, "maxLength": 16000, "description": "Self-contained task instructions and expected output for the subagent (required unless resuming via resume_run_id)." },
            "agent": { "type": "string", "maxLength": 64, "description": "Optional target agent id in this org (defaults to yourself). Its toolset is intersected with yours." },
            "tools": { "type": "array", "items": { "type": "string", "maxLength": 64 }, "maxItems": 64, "description": "Optional subset of tool names to grant the subagent (still intersected with your toolset)." },
            "max_steps": { "type": "integer", "minimum": 1, "maximum": 100, "description": "Optional step budget for the subagent." },
            "context": { "type": "string", "maxLength": 16000, "description": "Optional focused context snippet (parent chat history is not inherited)." },
            "share_workspace": { "type": "boolean", "description": "When true (default on Kanban card turns or when worktree/branch is set), the subagent runs inside your workspace so it can inspect files, build, and test running servers directly. Set false for an isolated workspace." },
            "worktree": { "type": "boolean", "description": "When true, provisions an isolated Git worktree (.meshstead/worktrees/<runId>) on a new branch inside the shared workspace." },
            "branch": { "type": "string", "maxLength": 120, "description": "Optional Git branch name for the worktree (sanitized under meshstead/). Implies worktree: true." },
            "resume_run_id": { "type": "string", "description": "Optional subagent run id to resume from its last durable checkpoint instead of starting a new run." },
            "additional_steps": { "type": "integer", "minimum": 0, "maximum": 100, "description": "Optional extra step budget to add when resuming a paused or failed subagent run." },
            "model_tier": { "type": "string", "enum": ["primary", "escalation"], "description": "Optional model tier for the subagent: \"primary\" (default) or \"escalation\" (uses the target agent's configured escalation model, falling back to primary if none is configured). Arbitrary model ids are not allowed." }
          }
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Delegate a focused task to an isolated subagent turn with clean context, intersected toolset, step budget, and durable completion delivery back to this thread.",
        Schema,
        ToolEffect.Write,
        TimeSpan.FromSeconds(15),
        Group: ToolGroups.Orchestration);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (_, error) = await PrepareAsync(call, ctx, services, ct);
        return error is not null ? ApprovalNeed.Fails(error) : null;
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var visibility = Visibility.Of(Scope.Room(ctx.Room));
        var (plan, error) = await PrepareAsync(call, ctx, services, ct);
        if (error is not null || plan is null)
            return ToolResult.Fail(error ?? "Delegation failed validation.", visibility);

        var clock = services.GetRequiredService<TimeProvider>();
        var now = clock.GetUtcNow();
        var store = services.GetRequiredService<IDocumentStore>();

        if (plan.ResumeRun is { } existing)
        {
            existing.AllowedTools = [.. plan.AllowedTools];
            if (plan.ParentSubagentRunId is not null)
            {
                existing.ParentSubagentRunId = plan.ParentSubagentRunId;
                existing.ParentSubagentCallId = call.CallId;
                if (plan.AdditionalSteps > 0)
                    existing.MaxSteps = Math.Min(SubagentSettings.MaxAllowedStepBudget, existing.MaxSteps + plan.AdditionalSteps);

                // Persist only here and let RunSubagentStepHandler.CommitStepAsync publish ResumeSubagentRun
                // atomically alongside WaitingOnChild + PendingChildRunIds so the child cannot finish first.
                await using var session = store.LightweightSession();
                session.Store(existing);
                await session.SaveChangesAsync(ct);
            }
            else
            {
                var resumeCmd = new ResumeSubagentRun(existing.Id, plan.AdditionalSteps);
                await using var session = store.LightweightSession();
                session.Store(existing);
                await MartenOutboxCommit.CommitWithMessageAsync(services, session, resumeCmd, ct);
            }

            if (services.GetService<ToolCallScope>() is { } resumeCallScope)
                resumeCallScope.LastSpawnedSubagentRunId = existing.Id;

            if (services.GetService<Meshstead.Rooms.IThreadActivityNotifier>() is { } resumeNotifier)
                await resumeNotifier.ActivityChangedAsync(ctx.Thread.Value, ctx.Room.Value, ct);

            return ToolResult.Ok(
                string.Create(CultureInfo.InvariantCulture,
                    $"Resumed subagent task {existing.Id} (agent: {existing.TargetAgentId}, step {existing.Step}/{plan.StepBudget}, resume #{existing.ResumeCount + 1}). Completion will be delivered back to this thread automatically."),
                visibility);
        }

        var runId = Guid.NewGuid();
        var run = new SubagentRun
        {
            Id = runId,
            OrgId = ctx.Org.Value,
            RoomId = ctx.Room.Value,
            ParentThreadId = ctx.Thread.Value,
            ParentTurnId = plan.RootParentTurnId,
            ParentAgentId = ctx.Agent.Value,
            ParentSubagentRunId = plan.ParentSubagentRunId,
            ParentSubagentCallId = plan.ParentSubagentRunId is not null ? call.CallId : null,
            SpeakerId = ctx.Speaker.Value,
            Audience = [.. ctx.Audience.Select(p => p.Value).Order()],
            InitiatedBy = [.. ctx.InitiatedBy],
            TargetAgentId = plan.TargetAgentId,
            Depth = plan.NextDepth,
            MaxDepth = plan.MaxDepth,
            MaxSteps = plan.StepBudget,
            AllowedTools = [.. plan.AllowedTools],
            TaskPrompt = plan.Task,
            ContextSummary = plan.Context,
            WorkspaceKeyOverride = plan.SharedWorkspaceKey,
            BoardCardId = Initiators.BoardCardOf(ctx.InitiatedBy),
            SharedPrefixGroupId = plan.SharedPrefixGroupId,
            SiblingIndex = plan.SiblingIndex,
            ModelTier = plan.ModelTier,
            Status = SubagentStatus.Queued,
            CreatedAt = now,
            Git = plan.UseWorktree
                ? new SubagentGitStatus
                {
                    Branch = SubagentWorktreeManager.SanitizeBranchName(plan.Branch, runId),
                    WorktreePath = SubagentWorktreeManager.WorktreeRelativePath(runId),
                    UpdatedAt = now,
                }
                : null,
        };

        // When spawned from inside an already-running subagent step, persist only as Queued here and let
        // RunSubagentStepHandler.CommitStepAsync publish StartSubagentRun atomically alongside WaitingOnChild
        // + PendingChildRunIds so the child cannot finish before the parent is ready to receive its result.
        if (plan.ParentSubagentRunId is not null)
        {
            await using var session = store.LightweightSession();
            session.Store(run);
            await session.SaveChangesAsync(ct);
        }
        else
        {
            var startCmd = new StartSubagentRun(run.Id);
            await using var session = store.LightweightSession();
            session.Store(run);
            await MartenOutboxCommit.CommitWithMessagesAsync(
                services,
                session,
                async outbox =>
                {
                    if (plan.StaggerDelay > TimeSpan.Zero)
                        await outbox.ScheduleAsync(startCmd, plan.StaggerDelay);
                    else
                        await outbox.PublishAsync(startCmd);
                },
                ct);
        }

        if (services.GetService<ToolCallScope>() is { } callScope)
            callScope.LastSpawnedSubagentRunId = run.Id;

        if (services.GetService<Meshstead.Rooms.IThreadActivityNotifier>() is { } notifier)
            await notifier.ActivityChangedAsync(ctx.Thread.Value, ctx.Room.Value, ct);

        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"Spawned subagent task {run.Id} (agent: {run.TargetAgentId}, depth: {run.Depth}/{run.MaxDepth}, step budget: {run.MaxSteps}). ");
        if (run.Git is { } git)
            sb.Append(CultureInfo.InvariantCulture, $"Git worktree branch: {git.Branch} ({git.WorktreePath}). ");
        if (run.ModelTier == SubagentModelTier.Escalation)
        {
            sb.Append(plan.EscalationModelConfigured
                ? "Model tier: escalation. "
                : $"Model tier: escalation requested, but {run.TargetAgentId} has no escalation model configured — will run on primary. ");
        }
        sb.Append(run.AllowedTools.Count > 0
            ? $"Allowed tools ({run.AllowedTools.Count}): {string.Join(", ", run.AllowedTools)}."
            : "Allowed tools: none (answer-only).");
        sb.Append(" Completion will be delivered back to this thread automatically — do not poll it with `process`, and wait for the result before moving a Kanban card to InReview or Done.");
        return ToolResult.Ok(sb.ToString(), visibility);
    }

    private sealed record DelegationPlan(
        string Task,
        string? Context,
        string TargetAgentId,
        int NextDepth,
        int MaxDepth,
        int StepBudget,
        IReadOnlyList<string> AllowedTools,
        Guid? ParentSubagentRunId,
        string? SharedWorkspaceKey,
        string SharedPrefixGroupId,
        int SiblingIndex,
        TimeSpan StaggerDelay,
        Guid RootParentTurnId,
        SubagentRun? ResumeRun = null,
        int AdditionalSteps = 0,
        bool UseWorktree = false,
        string? Branch = null,
        SubagentModelTier ModelTier = SubagentModelTier.Primary,
        bool EscalationModelConfigured = false);

    private static async Task<(DelegationPlan? Plan, string? Error)> PrepareAsync(
        ToolCall call,
        TurnContext ctx,
        IServiceProvider services,
        CancellationToken ct)
    {
        if (!TryParseArgs(call.ArgumentsJson, out var args, out var parseErr))
            return (null, parseErr);

        var settings = services.GetService<SubagentSettings>() ?? new SubagentSettings();
        var callScope = services.GetService<ToolCallScope>();
        var currentDepth = callScope?.DelegationDepth ?? 0;
        var parentSubRunId = callScope?.ParentSubagentRunId;

        var store = services.GetRequiredService<IDocumentStore>();
        var plugins = services.GetService<IPluginCatalog>();
        var registry = services.GetService<ToolRegistry>();
        var spendCaps = services.GetService<ISpendCapEnforcer>();

        IReadOnlyCollection<string> ExpandWorkspaceBrowser(IReadOnlyCollection<string> tools)
        {
            if (registry is null || tools.Contains(BrowserTool.Name, StringComparer.Ordinal))
                return tools;
            var hasWorkspace = tools.Any(name => registry.TryGet(name, out var t) && t.Definition.Group == ToolGroups.Workspace);
            return hasWorkspace ? [.. tools, BrowserTool.Name] : tools;
        }

        if (args.ResumeRunId is { } resumeRunId)
        {
            await using var rq = store.QuerySession();
            var existing = await rq.LoadAsync<SubagentRun>(resumeRunId, ct);
            if (existing is null
                || existing.OrgId != ctx.Org.Value
                || existing.RoomId != ctx.Room.Value
                || existing.ParentThreadId != ctx.Thread.Value
                || !string.Equals(existing.ParentAgentId, ctx.Agent.Value, StringComparison.Ordinal))
            {
                return (null, $"Subagent run \"{resumeRunId}\" was not found in this thread for this agent.");
            }
            if (!existing.CanResume)
                return (null, $"Subagent run \"{resumeRunId}\" is {existing.Status} and cannot be resumed.");
            if (existing.ResumeCount >= settings.MaxManualResumes)
                return (null, $"Subagent run \"{resumeRunId}\" has reached the maximum resume limit ({settings.MaxManualResumes}).");

            var resumeOrg = await rq.LoadAsync<Organization>(ctx.Org.Value, ct);
            var resumeParentAgent = await rq.LoadAsync<AgentDefinition>(ctx.Agent.Value, ct);
            if (resumeParentAgent is null || resumeParentAgent.OrgId != ctx.Org.Value)
                return (null, "Parent agent could not be loaded.");

            var resumeTargetAgent = existing.TargetAgentId == resumeParentAgent.Id
                ? resumeParentAgent
                : await rq.LoadAsync<AgentDefinition>(existing.TargetAgentId, ct);
            if (resumeTargetAgent is null || resumeTargetAgent.OrgId != ctx.Org.Value)
                return (null, $"No agent named \"{existing.TargetAgentId}\" exists in this organization.");
            if (spendCaps is not null && resumeTargetAgent.Runtime == AgentRuntimeKind.Native)
            {
                var effectiveAgent = existing.ModelTier == SubagentModelTier.Escalation && resumeTargetAgent.EscalationModel is not null
                    ? resumeTargetAgent.AsEscalated()
                    : resumeTargetAgent;
                var chain = effectiveAgent.Chain.Select(c => (c.Provider, c.Model)).ToList();
                var (allowedEntry, verdict) = await spendCaps.FindFirstAllowedChainEntryAsync(
                    ctx.Org.Value, ctx.Speaker.Value != Guid.Empty ? ctx.Speaker.Value : null, chain, ct: ct);
                if (allowedEntry is null && verdict.Blocked)
                    return (null, verdict.UserMessage);
            }

            var activeForResume = parentSubRunId is { } rSubId
                ? await rq.Query<SubagentRun>()
                    .CountAsync(r => r.ParentSubagentRunId == rSubId
                        && (r.Status == SubagentStatus.Queued || r.Status == SubagentStatus.Running || r.Status == SubagentStatus.WaitingOnChild), ct)
                : await rq.Query<SubagentRun>()
                    .CountAsync(r => r.ParentTurnId == ctx.Turn.Value && r.ParentSubagentRunId == null
                        && (r.Status == SubagentStatus.Queued || r.Status == SubagentStatus.Running || r.Status == SubagentStatus.WaitingOnChild), ct);
            if (activeForResume >= settings.MaxConcurrentPerTurn)
                return (null, $"Too many active subagent tasks for this turn (limit {settings.MaxConcurrentPerTurn}). Wait for existing subagents to finish.");

            bool IsResumePluginAllowed(string toolName) =>
                plugins is null || resumeOrg is null || resumeOrg.IsPluginEnabled(plugins.PluginOfTool(toolName));

            var callerTools = callScope?.EffectiveTools ?? ExpandWorkspaceBrowser(resumeParentAgent.Tools);
            var reintersected = SubagentDelegationPolicy.IntersectTools(
                callerTools,
                existing.AllowedTools,
                null,
                existing.Depth,
                existing.MaxDepth,
                IsResumePluginAllowed);

            var additional = Math.Clamp(args.AdditionalSteps ?? 0, 0, SubagentSettings.MaxAllowedStepBudget);
            var cappedBudget = Math.Min(SubagentSettings.MaxAllowedStepBudget, existing.MaxSteps + additional);
            return (new DelegationPlan(
                existing.TaskPrompt,
                existing.ContextSummary,
                existing.TargetAgentId,
                existing.Depth,
                existing.MaxDepth,
                cappedBudget,
                reintersected,
                parentSubRunId,
                existing.WorkspaceKeyOverride,
                existing.SharedPrefixGroupId ?? "",
                existing.SiblingIndex,
                TimeSpan.Zero,
                existing.ParentTurnId,
                ResumeRun: existing,
                AdditionalSteps: additional,
                ModelTier: existing.ModelTier), null);
        }

        if (SubagentDelegationPolicy.ValidateDepth(currentDepth, settings.MaxDepth) is { } depthErr)
            return (null, depthErr);

        var (budget, budgetErr) = SubagentDelegationPolicy.ResolveStepBudget(args.MaxSteps, settings);
        if (budgetErr is not null)
            return (null, budgetErr);

        var targetIdRaw = string.IsNullOrWhiteSpace(args.Agent) ? ctx.Agent.Value : args.Agent.Trim();
        if (!AgentId.TryParse(targetIdRaw, out var targetAgentId))
            return (null, $"\"{targetIdRaw}\" is not a valid agent id.");

        await using var q = store.QuerySession();
        var org = await q.LoadAsync<Organization>(ctx.Org.Value, ct);
        var parentAgent = await q.LoadAsync<AgentDefinition>(ctx.Agent.Value, ct);
        if (parentAgent is null || parentAgent.OrgId != ctx.Org.Value)
            return (null, "Parent agent could not be loaded.");

        var targetAgent = targetAgentId.Value == parentAgent.Id
            ? parentAgent
            : await q.LoadAsync<AgentDefinition>(targetAgentId.Value, ct);
        if (targetAgent is null || targetAgent.OrgId != ctx.Org.Value)
            return (null, $"No agent named \"{targetAgentId.Value}\" exists in this organization.");
        if (targetAgent.IsPersonalExternal)
            return (null, "Personal bridged device agents cannot be invoked as subagents.");

        if (spendCaps is not null && targetAgent.Runtime == AgentRuntimeKind.Native)
        {
            var effectiveAgent = args.ModelTier == SubagentModelTier.Escalation && targetAgent.EscalationModel is not null
                ? targetAgent.AsEscalated()
                : targetAgent;
            var chain = effectiveAgent.Chain.Select(c => (c.Provider, c.Model)).ToList();
            var (allowedEntry, verdict) = await spendCaps.FindFirstAllowedChainEntryAsync(
                ctx.Org.Value, ctx.Speaker.Value != Guid.Empty ? ctx.Speaker.Value : null, chain, ct: ct);
            if (allowedEntry is null && verdict.Blocked)
                return (null, verdict.UserMessage);
        }

        var parentSubRun = parentSubRunId is { } parentSubId
            ? await q.LoadAsync<SubagentRun>(parentSubId, ct)
            : null;
        var rootParentTurnId = parentSubRun is { ParentTurnId: var ptid } && ptid != Guid.Empty
            ? ptid
            : ctx.Turn.Value;

        var activeChildren = parentSubRunId is { } subId
            ? await q.Query<SubagentRun>()
                .CountAsync(r => r.ParentSubagentRunId == subId
                    && (r.Status == SubagentStatus.Queued || r.Status == SubagentStatus.Running || r.Status == SubagentStatus.WaitingOnChild), ct)
            : await q.Query<SubagentRun>()
                .CountAsync(r => r.ParentTurnId == ctx.Turn.Value && r.ParentSubagentRunId == null
                    && (r.Status == SubagentStatus.Queued || r.Status == SubagentStatus.Running || r.Status == SubagentStatus.WaitingOnChild), ct);

        if (activeChildren >= settings.MaxConcurrentPerTurn)
            return (null, $"Too many active subagent tasks for this turn (limit {settings.MaxConcurrentPerTurn}). Wait for existing subagents to finish.");

        bool IsNewPluginAllowed(string toolName) =>
            plugins is null || org is null || org.IsPluginEnabled(plugins.PluginOfTool(toolName));

        var parentTools = callScope?.EffectiveTools ?? ExpandWorkspaceBrowser(parentAgent.Tools);
        var targetTools = ExpandWorkspaceBrowser(targetAgent.Tools);
        var nextDepth = currentDepth + 1;
        var allowed = SubagentDelegationPolicy.IntersectTools(
            parentTools,
            targetTools,
            args.Tools,
            nextDepth,
            settings.MaxDepth,
            IsNewPluginAllowed);

        var useWorktree = args.Worktree == true || !string.IsNullOrWhiteSpace(args.Branch);
        if (useWorktree && args.ShareWorkspace == false)
            return (null, "\"worktree\" and \"branch\" require \"share_workspace\" to be true.");

        var shareWorkspace = args.ShareWorkspace ?? (useWorktree || Initiators.BoardCardOf(ctx.InitiatedBy) is not null);
        var sharedWorkspaceKey = shareWorkspace ? Workspaces.For(ctx).Key : null;
        var sharedPrefixGroupId = SubagentDelegationPolicy.ComputeSharedPrefixGroupId(
            ctx.Turn.Value,
            targetAgent.Id,
            allowed,
            args.Context,
            args.ModelTier);

        var siblingIndex = await ResolveSiblingIndexAsync(
            q,
            ctx,
            call.CallId,
            callScope,
            parentSubRunId,
            parentAgent,
            parentTools,
            nextDepth,
            settings.MaxDepth,
            IsNewPluginAllowed,
            ExpandWorkspaceBrowser,
            sharedPrefixGroupId,
            ct);

        var staggerDelay = SubagentDelegationPolicy.ComputeStaggerDelay(siblingIndex, settings);

        return (new DelegationPlan(
            args.Task,
            args.Context,
            targetAgent.Id,
            nextDepth,
            settings.MaxDepth,
            budget,
            allowed,
            parentSubRunId,
            sharedWorkspaceKey,
            sharedPrefixGroupId,
            siblingIndex,
            staggerDelay,
            rootParentTurnId,
            UseWorktree: useWorktree,
            Branch: args.Branch,
            ModelTier: args.ModelTier,
            EscalationModelConfigured: targetAgent.EscalationModel is not null), null);
    }

    private static async Task<int> ResolveSiblingIndexAsync(
        IQuerySession q,
        TurnContext ctx,
        string callId,
        ToolCallScope? callScope,
        Guid? parentSubRunId,
        AgentDefinition parentAgent,
        IReadOnlyCollection<string> parentTools,
        int nextDepth,
        int maxDepth,
        Func<string, bool> isPluginAllowed,
        Func<IReadOnlyCollection<string>, IReadOnlyCollection<string>> expandWorkspaceBrowser,
        string sharedPrefixGroupId,
        CancellationToken ct)
    {
        if (parentSubRunId is { } subId)
        {
            return await q.Query<SubagentRun>()
                .CountAsync(r => r.ParentSubagentRunId == subId && r.SharedPrefixGroupId == sharedPrefixGroupId, ct);
        }

        if (callScope is not null && callScope.Step > 0 && !string.IsNullOrEmpty(callId))
        {
            var stepRecord = await q.LoadAsync<Meshstead.Rooms.TurnStepRecord>(
                Meshstead.Rooms.TurnStepRecord.IdFor(ctx.Turn.Value, callScope.Step), ct);
            if (stepRecord is not null)
            {
                var matchedCount = 0;
                var agentCache = new Dictionary<string, AgentDefinition?>(StringComparer.Ordinal)
                {
                    [parentAgent.Id] = parentAgent,
                };
                foreach (var stepCall in stepRecord.Calls)
                {
                    if (!string.Equals(stepCall.Tool, Name, StringComparison.Ordinal))
                        continue;
                    if (string.Equals(stepCall.CallId, callId, StringComparison.Ordinal))
                        return matchedCount;

                    if (!TryParseArgs(stepCall.ArgumentsJson, out var siblingArgs, out _))
                        continue;
                    var siblingTargetRaw = string.IsNullOrWhiteSpace(siblingArgs.Agent) ? ctx.Agent.Value : siblingArgs.Agent.Trim();
                    if (!AgentId.TryParse(siblingTargetRaw, out var siblingTargetId))
                        continue;

                    if (!agentCache.TryGetValue(siblingTargetId.Value, out var siblingTarget))
                    {
                        siblingTarget = await q.LoadAsync<AgentDefinition>(siblingTargetId.Value, ct);
                        agentCache[siblingTargetId.Value] = siblingTarget;
                    }
                    if (siblingTarget is null || siblingTarget.OrgId != ctx.Org.Value)
                        continue;

                    var siblingAllowed = SubagentDelegationPolicy.IntersectTools(
                        parentTools,
                        expandWorkspaceBrowser(siblingTarget.Tools),
                        siblingArgs.Tools,
                        nextDepth,
                        maxDepth,
                        isPluginAllowed);
                    var siblingGroupId = SubagentDelegationPolicy.ComputeSharedPrefixGroupId(
                        ctx.Turn.Value,
                        siblingTarget.Id,
                        siblingAllowed,
                        siblingArgs.Context,
                        siblingArgs.ModelTier);
                    if (string.Equals(siblingGroupId, sharedPrefixGroupId, StringComparison.Ordinal))
                        matchedCount++;
                }
            }
        }

        return await q.Query<SubagentRun>()
            .CountAsync(r => r.ParentTurnId == ctx.Turn.Value
                && r.ParentSubagentRunId == null
                && r.SharedPrefixGroupId == sharedPrefixGroupId, ct);
    }

    internal sealed record Args(
        string Task,
        string? Agent,
        IReadOnlyList<string>? Tools,
        int? MaxSteps,
        string? Context,
        bool? ShareWorkspace,
        Guid? ResumeRunId = null,
        int? AdditionalSteps = null,
        bool? Worktree = null,
        string? Branch = null,
        SubagentModelTier ModelTier = SubagentModelTier.Primary);

    internal static bool TryParseArgs(string json, out Args args, out string error)
    {
        args = new Args("", null, null, null, null, null);
        error = "";
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(json);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            error = "The arguments were not valid JSON.";
            return false;
        }
        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "The arguments were not a JSON object.";
            return false;
        }

        Guid? resumeRunId = null;
        if (root.TryGetProperty("resume_run_id", out var resumeEl) && resumeEl.ValueKind != JsonValueKind.Null)
        {
            if (resumeEl.ValueKind != JsonValueKind.String || !Guid.TryParse(resumeEl.GetString(), out var parsedId))
            {
                error = "\"resume_run_id\" must be a valid run UUID.";
                return false;
            }
            resumeRunId = parsedId;
        }

        int? additionalSteps = null;
        if (root.TryGetProperty("additional_steps", out var addEl) && addEl.ValueKind != JsonValueKind.Null)
        {
            if (addEl.ValueKind != JsonValueKind.Number || !addEl.TryGetInt32(out var addVal) || addVal < 0)
            {
                error = "\"additional_steps\" must be a non-negative whole number.";
                return false;
            }
            additionalSteps = addVal;
        }

        var task = "";
        if (root.TryGetProperty("task", out var taskEl) && taskEl.ValueKind != JsonValueKind.Null)
        {
            if (taskEl.ValueKind != JsonValueKind.String)
            {
                error = "\"task\" must be text.";
                return false;
            }
            task = taskEl.GetString()!.Trim();
            if (task.Length > SubagentDelegationPolicy.MaxTaskChars)
            {
                error = $"\"task\" can be at most {SubagentDelegationPolicy.MaxTaskChars} characters.";
                return false;
            }
        }

        if (resumeRunId is null && task.Length == 0)
        {
            error = "\"task\" is required and cannot be blank unless \"resume_run_id\" is provided.";
            return false;
        }

        string? agent = null;
        if (root.TryGetProperty("agent", out var agentEl) && agentEl.ValueKind != JsonValueKind.Null)
        {
            if (agentEl.ValueKind != JsonValueKind.String)
            {
                error = "\"agent\" must be text.";
                return false;
            }
            agent = string.IsNullOrWhiteSpace(agentEl.GetString()) ? null : agentEl.GetString()!.Trim();
        }

        List<string>? tools = null;
        if (root.TryGetProperty("tools", out var toolsEl) && toolsEl.ValueKind != JsonValueKind.Null)
        {
            if (toolsEl.ValueKind != JsonValueKind.Array)
            {
                error = "\"tools\" must be an array of tool names.";
                return false;
            }
            tools = [];
            foreach (var item in toolsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    error = "Every entry in \"tools\" must be a string.";
                    return false;
                }
                var t = item.GetString()!.Trim();
                if (t.Length > 0) tools.Add(t);
            }
        }

        int? maxSteps = null;
        if (root.TryGetProperty("max_steps", out var stepsEl) && stepsEl.ValueKind != JsonValueKind.Null)
        {
            if (stepsEl.ValueKind != JsonValueKind.Number || !stepsEl.TryGetInt32(out var s))
            {
                error = "\"max_steps\" must be a whole number.";
                return false;
            }
            maxSteps = s;
        }

        string? context = null;
        if (root.TryGetProperty("context", out var ctxEl) && ctxEl.ValueKind != JsonValueKind.Null)
        {
            if (ctxEl.ValueKind != JsonValueKind.String)
            {
                error = "\"context\" must be text.";
                return false;
            }
            var c = ctxEl.GetString()!.Trim();
            if (c.Length > SubagentDelegationPolicy.MaxContextChars)
            {
                error = $"\"context\" can be at most {SubagentDelegationPolicy.MaxContextChars} characters.";
                return false;
            }
            if (c.Length > 0) context = c;
        }

        bool? shareWorkspace = null;
        if (root.TryGetProperty("share_workspace", out var swEl) && swEl.ValueKind != JsonValueKind.Null)
        {
            if (swEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = "\"share_workspace\" must be true or false.";
                return false;
            }
            shareWorkspace = swEl.GetBoolean();
        }

        bool? worktree = null;
        if (root.TryGetProperty("worktree", out var wtEl) && wtEl.ValueKind != JsonValueKind.Null)
        {
            if (wtEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = "\"worktree\" must be true or false.";
                return false;
            }
            worktree = wtEl.GetBoolean();
        }

        string? branch = null;
        if (root.TryGetProperty("branch", out var brEl) && brEl.ValueKind != JsonValueKind.Null)
        {
            if (brEl.ValueKind != JsonValueKind.String)
            {
                error = "\"branch\" must be text.";
                return false;
            }
            var b = brEl.GetString()!.Trim();
            if (b.Length > 120)
            {
                error = "\"branch\" can be at most 120 characters.";
                return false;
            }
            if (b.Length > 0) branch = b;
        }

        var modelTier = SubagentModelTier.Primary;
        if (root.TryGetProperty("model_tier", out var tierEl) && tierEl.ValueKind != JsonValueKind.Null)
        {
            if (tierEl.ValueKind != JsonValueKind.String)
            {
                error = "\"model_tier\" must be \"primary\" or \"escalation\".";
                return false;
            }
            var rawTier = tierEl.GetString()!.Trim();
            if (rawTier.Length == 0 || string.Equals(rawTier, "primary", StringComparison.OrdinalIgnoreCase))
                modelTier = SubagentModelTier.Primary;
            else if (string.Equals(rawTier, "escalation", StringComparison.OrdinalIgnoreCase))
                modelTier = SubagentModelTier.Escalation;
            else
            {
                error = $"\"model_tier\" must be \"primary\" or \"escalation\" (got \"{rawTier}\"). Arbitrary model ids are not allowed.";
                return false;
            }
        }

        args = new Args(task, agent, tools, maxSteps, context, shareWorkspace, resumeRunId, additionalSteps, worktree, branch, modelTier);
        return true;
    }
}
