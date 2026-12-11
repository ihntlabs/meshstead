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
using Wolverine.Marten;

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
            "task": { "type": "string", "minLength": 1, "maxLength": 16000, "description": "Self-contained task instructions and expected output for the subagent." },
            "agent": { "type": "string", "maxLength": 64, "description": "Optional target agent id in this org (defaults to yourself). Its toolset is intersected with yours." },
            "tools": { "type": "array", "items": { "type": "string", "maxLength": 64 }, "maxItems": 64, "description": "Optional subset of tool names to grant the subagent (still intersected with your toolset)." },
            "max_steps": { "type": "integer", "minimum": 1, "maximum": 100, "description": "Optional step budget for the subagent." },
            "context": { "type": "string", "maxLength": 16000, "description": "Optional focused context snippet (parent chat history is not inherited)." },
            "share_workspace": { "type": "boolean", "description": "When true (default on Kanban card turns), the subagent runs inside your workspace so it can inspect files, build, and test running servers directly. Set false for an isolated workspace." }
          },
          "required": ["task"]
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
        var run = new SubagentRun
        {
            Id = Guid.NewGuid(),
            OrgId = ctx.Org.Value,
            RoomId = ctx.Room.Value,
            ParentThreadId = ctx.Thread.Value,
            ParentTurnId = ctx.Turn.Value,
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
            Status = SubagentStatus.Queued,
            CreatedAt = now,
        };

        var store = services.GetRequiredService<IDocumentStore>();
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
            var committed = false;
            if (services.GetService<IServiceScopeFactory>() is { } scopeFactory)
            {
                await using var outboxScope = scopeFactory.CreateAsyncScope();
                if (outboxScope.ServiceProvider.GetService<IMartenOutbox>() is { } outbox)
                {
                    await using var session = store.LightweightSession();
                    outbox.Enroll(session);
                    session.Store(run);
                    if (plan.StaggerDelay > TimeSpan.Zero)
                        await outbox.ScheduleAsync(startCmd, plan.StaggerDelay);
                    else
                        await outbox.PublishAsync(startCmd);
                    await session.SaveChangesAsync(ct);
                    committed = true;
                }
            }
            if (!committed)
            {
                await using var session = store.LightweightSession();
                session.Store(run);
                await session.SaveChangesAsync(ct);
                var bus = services.GetRequiredService<IMessageBus>();
                if (plan.StaggerDelay > TimeSpan.Zero)
                    await bus.ScheduleAsync(startCmd, plan.StaggerDelay);
                else
                    await bus.PublishAsync(startCmd);
            }
        }

        if (services.GetService<ToolCallScope>() is { } callScope)
            callScope.LastSpawnedSubagentRunId = run.Id;

        if (services.GetService<Meshstead.Rooms.IThreadActivityNotifier>() is { } notifier)
            await notifier.ActivityChangedAsync(ctx.Thread.Value, ctx.Room.Value, ct);

        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"Spawned subagent task {run.Id} (agent: {run.TargetAgentId}, depth: {run.Depth}/{run.MaxDepth}, step budget: {run.MaxSteps}). ");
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
        TimeSpan StaggerDelay);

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

        if (SubagentDelegationPolicy.ValidateDepth(currentDepth, settings.MaxDepth) is { } depthErr)
            return (null, depthErr);

        var (budget, budgetErr) = SubagentDelegationPolicy.ResolveStepBudget(args.MaxSteps, settings);
        if (budgetErr is not null)
            return (null, budgetErr);

        var targetIdRaw = string.IsNullOrWhiteSpace(args.Agent) ? ctx.Agent.Value : args.Agent.Trim();
        if (!AgentId.TryParse(targetIdRaw, out var targetAgentId))
            return (null, $"\"{targetIdRaw}\" is not a valid agent id.");

        var store = services.GetRequiredService<IDocumentStore>();
        var plugins = services.GetService<IPluginCatalog>();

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

        var activeChildren = parentSubRunId is { } subId
            ? await q.Query<SubagentRun>()
                .CountAsync(r => r.ParentSubagentRunId == subId
                    && (r.Status == SubagentStatus.Queued || r.Status == SubagentStatus.Running || r.Status == SubagentStatus.WaitingOnChild), ct)
            : await q.Query<SubagentRun>()
                .CountAsync(r => r.ParentTurnId == ctx.Turn.Value && r.ParentSubagentRunId == null
                    && (r.Status == SubagentStatus.Queued || r.Status == SubagentStatus.Running || r.Status == SubagentStatus.WaitingOnChild), ct);

        if (activeChildren >= settings.MaxConcurrentPerTurn)
            return (null, $"Too many active subagent tasks for this turn (limit {settings.MaxConcurrentPerTurn}). Wait for existing subagents to finish.");

        bool IsPluginAllowed(string toolName) =>
            plugins is null || org is null || org.IsPluginEnabled(plugins.PluginOfTool(toolName));

        var registry = services.GetService<ToolRegistry>();
        IReadOnlyCollection<string> ExpandWorkspaceBrowser(IReadOnlyCollection<string> tools)
        {
            if (registry is null || tools.Contains(BrowserTool.Name, StringComparer.Ordinal))
                return tools;
            var hasWorkspace = tools.Any(name => registry.TryGet(name, out var t) && t.Definition.Group == ToolGroups.Workspace);
            return hasWorkspace ? [.. tools, BrowserTool.Name] : tools;
        }

        var parentTools = callScope?.EffectiveTools ?? ExpandWorkspaceBrowser(parentAgent.Tools);
        var targetTools = ExpandWorkspaceBrowser(targetAgent.Tools);
        var nextDepth = currentDepth + 1;
        var allowed = SubagentDelegationPolicy.IntersectTools(
            parentTools,
            targetTools,
            args.Tools,
            nextDepth,
            settings.MaxDepth,
            IsPluginAllowed);

        var shareWorkspace = args.ShareWorkspace ?? (Initiators.BoardCardOf(ctx.InitiatedBy) is not null);
        var sharedWorkspaceKey = shareWorkspace ? Workspaces.For(ctx).Key : null;
        var sharedPrefixGroupId = SubagentDelegationPolicy.ComputeSharedPrefixGroupId(
            ctx.Turn.Value,
            targetAgent.Id,
            allowed,
            args.Context);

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
            IsPluginAllowed,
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
            staggerDelay), null);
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
                        siblingArgs.Context);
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

    private sealed record Args(string Task, string? Agent, IReadOnlyList<string>? Tools, int? MaxSteps, string? Context, bool? ShareWorkspace);

    private static bool TryParseArgs(string json, out Args args, out string error)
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

        if (!root.TryGetProperty("task", out var taskEl) || taskEl.ValueKind != JsonValueKind.String)
        {
            error = "\"task\" is required and must be text.";
            return false;
        }
        var task = taskEl.GetString()!.Trim();
        if (task.Length == 0)
        {
            error = "\"task\" cannot be blank.";
            return false;
        }
        if (task.Length > SubagentDelegationPolicy.MaxTaskChars)
        {
            error = $"\"task\" can be at most {SubagentDelegationPolicy.MaxTaskChars} characters.";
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

        args = new Args(task, agent, tools, maxSteps, context, shareWorkspace);
        return true;
    }
}
