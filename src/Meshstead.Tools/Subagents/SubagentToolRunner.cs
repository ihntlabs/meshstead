using System.Globalization;
using System.Text.Json;
using JasperFx;
using Marten;
using Meshstead.Agents;
using Meshstead.Devices;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Subagents;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools.Subagents;

/// <summary>
/// Executes tool calls for an isolated subagent step, enforcing intersected toolsets,
/// secret scrubbing, and unattended approval denial (subagents never block on interactive cards).
/// </summary>
public sealed class SubagentToolRunner(
    ToolRegistry registry,
    ToolSettings settings,
    IDocumentStore store,
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<SubagentToolRunner> logger) : ISubagentToolRunner
{
    public async Task<SubagentToolExecutionResult> ExecuteAsync(SubagentToolRequest request, CancellationToken ct)
    {
        var roomScope = Scope.Room(request.Context.Room).ToString();
        var name = request.Call.Tool;
        if (NodeAccess.IsDeviceToolName(name))
        {
            return new SubagentToolExecutionResult(
                ToolOutcome.Refused,
                NodeAccess.PrivateRoomOnlyRefusal,
                roomScope,
                false);
        }
        var allowedSet = request.AllowedTools.ToHashSet(StringComparer.Ordinal);
        allowedSet.Add(ArtifactReadTool.Name);

        if (!allowedSet.Contains(name))
        {
            return new SubagentToolExecutionResult(
                ToolOutcome.Refused,
                $"{name} is not in this subagent's allowed toolset.",
                roomScope,
                false);
        }

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;

        var callScope = services.GetRequiredService<ToolCallScope>();
        callScope.TurnId = request.SubagentRunId;
        callScope.Context = request.Context;
        callScope.Step = request.Step;
        callScope.CallId = request.Call.CallId;
        callScope.DelegationDepth = request.DelegationDepth;
        callScope.ParentSubagentRunId = request.SubagentRunId;
        callScope.EffectiveTools = request.AllowedTools;
        var cap = Math.Max(1, Math.Min(settings.MaxResultChars, request.MaxResultChars ?? int.MaxValue));
        callScope.MaxResultChars = cap;

        ITool? tool;
        if (registry.TryGet(name, out var builtIn))
        {
            if (services.GetService<IPluginCatalog>()?.PluginOfTool(name) is { } pluginId)
            {
                await using var orgQ = store.QuerySession();
                var org = await orgQ.LoadAsync<Organization>(request.Context.Org.Value, ct);
                if (org is not null && !org.IsPluginEnabled(pluginId))
                {
                    return new SubagentToolExecutionResult(
                        ToolOutcome.Refused,
                        "This tool's plugin is disabled for your organization.",
                        roomScope,
                        false);
                }
            }
            tool = builtIn;
        }
        else if (name.StartsWith("mcp_", StringComparison.Ordinal)
            && await services.GetRequiredService<McpServerStore>().FindToolAsync(request.Context.Org, name, ct) is { } foundMcp)
        {
            if (!foundMcp.Spec.ModelVisible)
            {
                return new SubagentToolExecutionResult(
                    ToolOutcome.Refused,
                    $"Tool '{name}' is restricted to interactive app requests and cannot be called directly by the model.",
                    roomScope,
                    false);
            }
            tool = new McpDynamicTool(foundMcp.Server, foundMcp.Spec);
        }
        else if (name.StartsWith(Devices.BridgeMcpDynamicTool.Prefix, StringComparison.Ordinal)
            && await Devices.BridgeMcpDynamicTool.FindToolAsync(name, request.Context, services, ct) is { } foundBridgeMcp)
        {
            tool = foundBridgeMcp;
        }
        else
        {
            return new SubagentToolExecutionResult(
                ToolOutcome.Refused,
                $"There is no tool named '{name}'.",
                roomScope,
                false);
        }

        if (!IsJsonObject(request.Call.ArgumentsJson))
        {
            return new SubagentToolExecutionResult(
                ToolOutcome.Refused,
                "The arguments were not a JSON object. Send the call again with valid JSON.",
                roomScope,
                false);
        }

        var def = tool.Definition;
        var claimed = def.Effect != ToolEffect.Read;
        var runId = ToolRun.IdFor(request.SubagentRunId, request.Call.CallId);
        if (claimed && await EarlierAnswerAsync(runId, def.Name, roomScope, ct) is { } earlier)
            return earlier;

        // Scrub secrets from arguments before checking or invoking.
        var held = await ListSecretsAsync(services, ct);
        if (held is null)
        {
            return new SubagentToolExecutionResult(
                ToolOutcome.Refused,
                SecretForms.NotChecked,
                roomScope,
                false);
        }

        var scrubbedCall = request.Call with { ArgumentsJson = SecretForms.Scrub(request.Call.ArgumentsJson, held) };

        if (tool.Definition.Effect == ToolEffect.Destructive)
        {
            return new SubagentToolExecutionResult(
                ToolOutcome.Denied,
                $"{tool.Definition.Name} is destructive and cannot run inside an unattended subagent.",
                roomScope,
                false);
        }

        var need = await tool.ApprovalNeededAsync(scrubbedCall, request.Context, services, ct);
        if (need is not null)
        {
            if (need.Failure is { } failure)
            {
                return new SubagentToolExecutionResult(ToolOutcome.Failed, failure, roomScope, false);
            }
            var approvedKey = await TryCoverApprovalAsync(scrubbedCall, request, need, services, ct);
            if (approvedKey is null)
            {
                return new SubagentToolExecutionResult(
                    ToolOutcome.Denied,
                    $"Action requires human approval ({need.Reason}) and cannot be approved inside an unattended subagent.",
                    roomScope,
                    false);
            }
            callScope.Approved = true;
            callScope.ApprovedKey = approvedKey;
        }

        var budget = await ResolveBudgetAsync(def, request.Context.Agent.Value, ct);
        callScope.Budget = budget;

        if (claimed && !await ClaimAsync(runId, request.Context.Thread.Value, def.Name, ct))
        {
            return await EarlierAnswerAsync(runId, def.Name, roomScope, ct)
                ?? Uncertain(def.Name, roomScope);
        }

        using var timeout = new CancellationTokenSource(budget, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        var execResult = await InvokeAndFormatAsync(tool, scrubbedCall, request, callScope, roomScope, cap, budget, services, linked.Token, timeout.Token, ct);
        if (claimed)
            await FinishAsync(runId, def.Name, request, execResult);
        return execResult;
    }

    private async Task<string?> TryCoverApprovalAsync(
        ToolCall scrubbedCall,
        SubagentToolRequest request,
        ApprovalNeed need,
        IServiceProvider services,
        CancellationToken ct)
    {
        if (scrubbedCall.ArgumentsJson.Contains(SecretForms.Unchecked, StringComparison.Ordinal))
            return null;
        if (need.StandingKey is null && need.TurnKey is null)
            return null;

        var ctx = request.Context;
        var now = clock.GetUtcNow();
        var pending = new PendingApproval
        {
            TurnId = request.SubagentRunId,
            Step = request.Step,
            CallId = scrubbedCall.CallId,
            Agent = ctx.Agent.Value,
            Tool = scrubbedCall.Tool,
            ArgumentsJson = scrubbedCall.ArgumentsJson,
            Owner = ctx.Speaker.Value,
            Target = need.Target.ToString(),
            Audience = [.. ctx.Audience.Select(p => p.Value).Order()],
            Reason = need.Reason,
            RequestedAt = now,
            ExpiresAt = now.AddMinutes(5),
            TurnKey = need.TurnKey,
            StandingKey = need.StandingKey,
            StandingLabel = need.StandingLabel,
            TurnLabel = need.TurnLabel,
        };

        var orgSnapshot = await services.GetRequiredService<IOrgSnapshotSource>().GetAsync(ctx.Org, ct);

        await using var q = store.QuerySession();
        var batch = q.CreateBatchQuery();
        var threadRead = batch.Load<ConversationThread>(ctx.Thread.Value);
        var roomRead = batch.Load<Room>(ctx.Room.Value);
        var runRead = batch.Load<SubagentRun>(request.SubagentRunId);
        var jobId = Initiators.JobOf(ctx.InitiatedBy);
        var jobRead = jobId is { } jid ? JobStore.AddLoad(batch, jid) : null;

        IReadOnlyList<string> standingParts = [];
        List<Guid>? standingIds = null;
        Task<IReadOnlyList<StandingApprovalRule>>? standingManyRead = null;
        Task<StandingApprovalRule?>? standingSingleRead = null;
        if (need.StandingKey is { } sk)
        {
            standingParts = ApprovalKeys.Parts(sk);
            var exactId = StandingApprovals.IdFor(ctx.Speaker.Value, scrubbedCall.Tool, pending.Target, sk);
            if (standingParts.Count >= 2)
            {
                standingIds = [exactId, .. standingParts.Select(p => StandingApprovals.IdFor(ctx.Speaker.Value, scrubbedCall.Tool, pending.Target, p))];
                standingManyRead = batch.LoadMany<StandingApprovalRule>().ById(standingIds);
            }
            else
            {
                standingSingleRead = batch.Load<StandingApprovalRule>(exactId);
            }
        }

        await batch.Execute(ct);

        var thread = await threadRead;
        var room = await roomRead;
        var run = await runRead;
        var job = jobRead is not null ? await jobRead : null;

        if (room is null or { Archived: true } or { Gone: true } || !room.People.Contains(ctx.Speaker.Value))
            return null;
        if (thread is null or { Closed: true })
            return null;
        if (run is null)
            return null;

        var rootRun = await ResolveRootRunAsync(q, run, ct);
        if (rootRun is null || rootRun.ParentTurnId == Guid.Empty)
            return null;

        var parentTurn = await q.LoadAsync<TurnRecord>(rootRun.ParentTurnId, ct);
        if (parentTurn is null || parentTurn.Mode == TurnMode.Optional)
            return null;

        if (need.StandingKey is { } standingKey
            && ApprovalAuthority.MayAlwaysAllow(ctx.Speaker, pending, ctx.Room, orgSnapshot)
            && await IsCoveredByStandingRulesAsync(
                ctx.Org.Value, ctx.Speaker.Value, scrubbedCall.Tool, pending.Target, standingKey,
                standingParts, standingIds, standingSingleRead, standingManyRead))
        {
            return standingKey;
        }

        if (need.TurnKey is { } turnKey
            && ApprovalAuthority.MayYolo(ctx.Speaker, pending, ctx.Room, orgSnapshot))
        {
            bool yoloActive;
            if (Initiators.ByJob(ctx.InitiatedBy))
            {
                yoloActive = job is { Yolo: true, State: JobState.On, MayEnableYolo: true }
                    && job.OrgId == ctx.Org.Value
                    && job.Owner == ctx.Speaker.Value;
            }
            else if (Initiators.BySpeaker(ctx.InitiatedBy, ctx.Speaker))
            {
                yoloActive = thread.IsYoloActive(ctx.Speaker.Value, now);
            }
            else
            {
                yoloActive = false;
            }

            if (yoloActive)
                return turnKey;
        }

        return null;
    }

    private static async Task<SubagentRun?> ResolveRootRunAsync(IQuerySession q, SubagentRun run, CancellationToken ct)
    {
        var current = run;
        var hops = 0;
        while (current.ParentSubagentRunId is { } parentSubId && hops < 10)
        {
            var parent = await q.LoadAsync<SubagentRun>(parentSubId, ct);
            if (parent is null)
                return null;
            current = parent;
            hops++;
        }
        return current.ParentSubagentRunId is null ? current : null;
    }

    private static async Task<bool> IsCoveredByStandingRulesAsync(
        Guid orgId,
        Guid owner,
        string tool,
        string target,
        string key,
        IReadOnlyList<string> parts,
        List<Guid>? ids,
        Task<StandingApprovalRule?>? singleRead,
        Task<IReadOnlyList<StandingApprovalRule>>? manyRead)
    {
        if (singleRead is not null)
        {
            var exact = await singleRead;
            return exact is not null && exact.OrgId == orgId && exact.Covers(owner, tool, target, key);
        }

        if (manyRead is null || ids is null || parts.Count < 2)
            return false;

        var loaded = await manyRead;
        var byId = loaded.ToDictionary(r => r.Id);
        if (byId.TryGetValue(ids[0], out var exactRule) && exactRule.OrgId == orgId && exactRule.Covers(owner, tool, target, key))
            return true;

        for (var i = 0; i < parts.Count; i++)
        {
            if (!byId.TryGetValue(ids[i + 1], out var rule) || rule.OrgId != orgId || !rule.Covers(owner, tool, target, parts[i]))
                return false;
        }
        return true;
    }

    private async Task<SubagentToolExecutionResult> InvokeAndFormatAsync(
        ITool tool,
        ToolCall scrubbedCall,
        SubagentToolRequest request,
        ToolCallScope callScope,
        string roomScope,
        int cap,
        TimeSpan budget,
        IServiceProvider services,
        CancellationToken linkedToken,
        CancellationToken timeoutToken,
        CancellationToken ct)
    {
        var name = scrubbedCall.Tool;
        ToolResult? result;
        try
        {
            using var wsScope = Meshstead.WorkspaceBindings.WorkspaceExecutionContext.PushTurn(
                request.Context,
                callScope.ParentSubagentRunId ?? request.SubagentRunId,
                Math.Max(1, request.DelegationDepth));
            result = await tool.InvokeAsync(scrubbedCall, request.Context, services, linkedToken).WaitAsync(linkedToken);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new SubagentToolExecutionResult(ToolOutcome.Failed, $"{tool.Definition.Name} was stopped before it finished.", roomScope, false);
        }
        catch (OperationCanceledException) when (timeoutToken.IsCancellationRequested)
        {
            var seconds = budget.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            return new SubagentToolExecutionResult(ToolOutcome.Failed, $"{tool.Definition.Name} did not finish within {seconds} seconds.", roomScope, false);
        }
        catch (Exception e)
        {
            var cleanErr = await CleanAsync(e.Message, services);
            var msg = Cut(cleanErr.Text, ExecuteToolHandler.MaxErrorChars);
            logger.LogWarning("Subagent tool {Tool} failed on run {RunId}: {Error}", tool.Definition.Name, request.SubagentRunId, e.GetType().Name);
            return new SubagentToolExecutionResult(ToolOutcome.Failed, msg, roomScope, false);
        }

        if (result is null || result.Visibility is null)
            return new SubagentToolExecutionResult(ToolOutcome.Failed, $"{tool.Definition.Name} returned no valid result.", roomScope, false);

        var orgSnapshot = await services.GetRequiredService<IOrgSnapshotSource>().GetAsync(request.Context.Org, ct);
        var resultScope = result.Visibility.Scope.ToString();
        if (!VisibilityPolicy.UsableFor(request.Context.Audience, result.Visibility, orgSnapshot))
        {
            return new SubagentToolExecutionResult(
                result.Outcome,
                SubagentDelegationPolicy.WithheldResult,
                resultScope,
                false,
                callScope.LastSpawnedSubagentRunId,
                Withheld: true);
        }

        var (cleaned, windowCut) = await CleanAsync(result.Content ?? "", services);
        var truncated = windowCut || cleaned.Length > cap;
        var inlineCap = Math.Min(settings.InlineResultChars, cap);
        var totalLength = windowCut ? (result.Content?.Length ?? cleaned.Length) : cleaned.Length;
        string finalText;
        string? contentId = null;
        int? contentLength = null;
        int? cutAtChars = null;
        if (truncated || cleaned.Length > inlineCap)
        {
            var saved = await SpillAsync(
                cleaned,
                totalLength,
                name,
                resultScope,
                request,
                services,
                ct);
            if (saved is not null)
            {
                var preview = Cut(cleaned, Math.Min(settings.PreviewChars, cap));
                contentId = saved.Id;
                contentLength = totalLength;
                if (truncated)
                {
                    int? noticeCap = cleaned.Length <= cap ? null : cap;
                    finalText = $"{preview}\n{CutNotice(noticeCap, saved)}";
                    cutAtChars = noticeCap;
                }
                else
                {
                    finalText = preview;
                }
            }
            else
            {
                finalText = !truncated
                    ? cleaned
                    : cleaned.Length <= cap
                        ? cleaned
                        : $"{Cut(cleaned, cap)}\n{CutNotice(cap, null)}";
            }
        }
        else
        {
            finalText = cleaned;
        }

        return new SubagentToolExecutionResult(
            result.Outcome,
            finalText,
            resultScope,
            truncated,
            callScope.LastSpawnedSubagentRunId,
            ContentId: contentId,
            ContentLength: contentLength,
            CutAtChars: cutAtChars);
    }

    private async Task<bool> ClaimAsync(string runId, Guid threadId, string tool, CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        session.Insert(new ToolRun { Id = runId, ThreadId = threadId, Tool = tool, StartedAt = clock.GetUtcNow() });
        try
        {
            await session.SaveChangesAsync(ct);
            return true;
        }
        catch (DocumentAlreadyExistsException)
        {
            return false;
        }
    }

    private async Task<SubagentToolExecutionResult?> EarlierAnswerAsync(string runId, string tool, string roomScope, CancellationToken ct)
    {
        await using var query = store.QuerySession();
        var run = await query.LoadAsync<ToolRun>(runId, ct);
        if (run is null) return null;
        if (run.Reply is { } reply)
        {
            return new SubagentToolExecutionResult(
                reply.Outcome,
                reply.Content,
                reply.Scope,
                reply.Truncated,
                Withheld: string.Equals(reply.Content, SubagentDelegationPolicy.WithheldResult, StringComparison.Ordinal),
                ContentId: reply.ContentId,
                ContentLength: reply.ContentLength,
                CutAtChars: reply.CutAtChars);
        }
        return Uncertain(tool, roomScope);
    }

    private async Task FinishAsync(string runId, string tool, SubagentToolRequest request, SubagentToolExecutionResult result)
    {
        try
        {
            await using var session = store.LightweightSession();
            var run = await session.LoadAsync<ToolRun>(runId) ?? new ToolRun { Id = runId, ThreadId = request.Context.Thread.Value, Tool = tool, StartedAt = clock.GetUtcNow() };
            run.ThreadId ??= request.Context.Thread.Value;
            run.FinishedAt = clock.GetUtcNow();
            run.Reply = new ToolExecuted(
                request.Context.Thread.Value,
                request.SubagentRunId,
                request.Step,
                request.Call.CallId,
                result.Outcome,
                result.Content,
                result.Scope,
                result.Truncated,
                ContentId: result.ContentId,
                ContentLength: result.ContentLength,
                CutAtChars: result.CutAtChars);
            session.Store(run);
            await session.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogError("The answer of subagent tool call {RunId} ({Tool}) could not be stored ({Error})", runId, tool, e.GetType().Name);
        }
    }

    private static SubagentToolExecutionResult Uncertain(string tool, string roomScope) =>
        new(ToolOutcome.Failed, $"{tool} may or may not have finished: it was interrupted. Check before trying again.", roomScope, false);

    private async Task<Artifact?> SpillAsync(
        string whole,
        int length,
        string toolName,
        string resultScope,
        SubagentToolRequest request,
        IServiceProvider services,
        CancellationToken ct)
    {
        var id = ToolRun.IdFor(request.SubagentRunId, request.Call.CallId);
        try
        {
            var kept = Cut(whole, settings.MaxArtifactChars);
            var artifact = new Artifact
            {
                Id = id,
                OrgId = request.Context.Org.Value,
                ThreadId = request.Context.Thread.Value,
                Kind = Artifact.ToolResult,
                Name = toolName,
                Scope = resultScope,
                Text = kept,
                Length = length,
                Cut = kept.Length < length,
                CreatedInTurn = request.SubagentRunId,
                CreatedAt = clock.GetUtcNow(),
            };
            await services.GetRequiredService<ArtifactStore>().SaveAsync(artifact, ct);
            return artifact;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // Log artifact ID and exception type only — never tool output text.
            logger.LogError("Subagent artifact {ArtifactId} could not be saved ({Error}); its result is answered cut, without it", id, e.GetType().Name);
            return null;
        }
    }

    private static string CutNotice(int? cap, Artifact? kept)
    {
        static string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);
        var at = cap is { } c ? $"Result cut at {N(c)} characters." : "Result truncated.";
        if (kept is null) return $"[{at}]";
        var saved = kept.Cut
            ? $"The first {N(kept.Text.Length)} of its {N(kept.Length)} characters are saved as artifact {kept.Id}."
            : $"All {N(kept.Length)} characters are saved as artifact {kept.Id}.";
        return $"[{at} {saved} Call artifact_read(id: \"{kept.Id}\") to inspect.]";
    }

    private async Task<TimeSpan> ResolveBudgetAsync(ToolDefinition def, string agentId, CancellationToken ct)
    {
        if (!ToolLimits.IsLong(def)) return def.Timeout;
        await using var q = store.QuerySession();
        var agent = await q.LoadAsync<AgentDefinition>(agentId, ct);
        var seconds = agent?.BudgetSecondsFor(def) ?? (int)ToolRegistry.DefaultLongBudget.TotalSeconds;
        var budget = TimeSpan.FromSeconds(seconds);
        return budget < def.Timeout ? budget : def.Timeout;
    }

    private static async Task<IReadOnlyList<string>?> ListSecretsAsync(IServiceProvider services, CancellationToken ct)
    {
        try
        {
            var all = new List<string>();
            foreach (var source in services.GetServices<IKnownSecrets>())
                all.AddRange(await source.ListAsync(ct));
            return all;
        }
        catch
        {
            return null;
        }
    }

    private async Task<(string Text, bool Cut)> CleanAsync(string raw, IServiceProvider services)
    {
        try
        {
            var listed = new List<string>();
            foreach (var source in services.GetServices<IKnownSecrets>())
                listed.AddRange(source.ForContent(await source.ListAsync(CancellationToken.None)));
            var held = HeldSecrets.Of(listed);
            var clean = AnswerText.Clean(raw, held, out _, out _);
            return (clean, false);
        }
        catch (Exception e)
        {
            logger.LogWarning("Could not scrub subagent tool output ({Error})", e.GetType().Name);
            return (SecretForms.Unchecked, false);
        }
    }

    private static bool IsJsonObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..TextCuts.End(text, max)];
}
