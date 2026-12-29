using System.Globalization;
using System.Text.Json;
using Marten;
using JasperFx;
using Meshstead.Artifacts;
using Meshstead.Devices;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Secrets;
using Meshstead.Tools.Devices;
using Meshstead.Tools.Mcp;
using Meshstead.Turns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools;

/// <summary>
/// Runs one tool call for the agent module and answers with a <see cref="ToolExecuted"/>, or with a
/// <see cref="ToolApprovalNeeded"/> when the call must be approved first. The reply is cascaded back.
/// This handler never throws: every path, including a broken tool, answers, except a call for a thread that is missing or
/// closed (deleted): that runs nothing, stores nothing and answers nothing, because there is no turn left to hear it.
/// <para>
/// The tool runs for at most the shorter of its own timeout and the call's budget (<see cref="ExecuteTool.BudgetSeconds"/>).
/// A long tool's call that arrives with no budget (a message from before budgets) gets <see cref="ToolRegistry.DefaultLongBudget"/>,
/// never its full timeout. What the call is, its budget included, is put in the message's scope (<see cref="ToolCallScope"/>).
/// </para>
/// </summary>
public static class ExecuteToolHandler
{
    public const int MaxErrorChars = 2_048;

    /// <summary>
    /// Which of <paramref name="need"/>'s keys a call widened with <paramref name="mode"/> must still match: the turn key for a
    /// grant for the turn, the standing key for "always" and a standing rule. Null (never matched) for any other mode, or none.
    /// </summary>
    private static string? KeyOf(ApprovalNeed need, string? mode) => mode switch
    {
        Meshstead.Rooms.ApprovalModes.Turn or Meshstead.Rooms.ApprovalModes.TurnAllowance or Meshstead.Rooms.ApprovalModes.Yolo => need.TurnKey,
        Meshstead.Rooms.ApprovalModes.Always or Meshstead.Rooms.ApprovalModes.StandingRule => need.StandingKey,
        _ => null,
    };

    public static async Task<object?> Handle(ExecuteTool cmd, ToolRegistry registry, ToolSettings settings, IDocumentStore store,
        IServiceScopeFactory scopes, TimeProvider clock, ILogger<ExecuteTool> logger, CancellationToken ct, TurnDrainCoordinator? drain = null)
    {
        using var _ = drain?.EnterActive();
        return await AnswerAsync(cmd, registry, settings, store, scopes, clock, logger, ct);
    }

    internal static async Task<object?> AnswerAsync(ExecuteTool cmd, ToolRegistry registry, ToolSettings settings, IDocumentStore store,
        IServiceScopeFactory scopes, TimeProvider clock, ILogger<ExecuteTool> logger, CancellationToken ct,
        Func<OrgId, string, CancellationToken, Task<(Meshstead.Mcp.McpServer Server, Meshstead.Mcp.McpToolSpec Spec)?>>? mcpToolLookup = null)
    {
        // Read with care: everything that can fail is inside the try, so that even a malformed message is answered.
        var room = Visibility.Of(Scope.Room(new RoomId(cmd.Context?.Room ?? Guid.Empty)));
        var name = cmd.Call.Tool;
        AsyncServiceScope? scope = null;
        Task? running = null;

        try
        {
            var ctx = cmd.Context!.ToContext();
            // The scope a tool resolves from, one per message. (Wolverine 6 refuses a handler that takes IServiceProvider
            // directly, so the handler opens the message's scope itself.)
            scope = scopes.CreateAsyncScope();
            var services = scope.Value.ServiceProvider;
            // Before anything is run or stored: a call queued before its chat was deleted must not run, and a call for a thread
            // that never existed has no turn to hear it. Closing a thread is committed before its tools are told.
            if (!await services.GetRequiredService<IThreadStatus>().IsOpenAsync(cmd.ThreadId, ct))
            {
                logger.LogInformation("Tool call {CallId} ({Tool}) for turn {TurnId} found its thread {ThreadId} missing or closed; not run.",
                    cmd.Call.CallId, name, cmd.TurnId, cmd.ThreadId);
                return null;
            }
            var call = services.GetRequiredService<ToolCallScope>();
            call.TurnId = cmd.TurnId;
            call.Context = ctx;
            call.Step = cmd.Step;
            call.CallId = cmd.Call.CallId;
            call.MaxResultChars = ResultCap(settings, cmd);
            // The key an approved call was widened under (Task 18): null for one approved once.
            call.ApprovedKey = cmd.ApprovedKey;

            if (registry.TryGet(name, out var tool))
            {
                if (services.GetService<IPluginCatalog>()?.PluginOfTool(name) is { } pluginId)
                {
                    await using var orgQ = store.QuerySession();
                    var org = await orgQ.LoadAsync<Organization>(ctx.Org.Value, ct);
                    if (org is not null && !org.IsPluginEnabled(pluginId))
                        return Reply(cmd, ToolOutcome.Refused, "This tool's plugin is disabled for your organization.", room);
                }
            }
            else if (name.StartsWith("mcp_", StringComparison.Ordinal)
                && await (mcpToolLookup is not null
                    ? mcpToolLookup(ctx.Org, name, ct)
                    : services.GetRequiredService<McpServerStore>().FindToolAsync(ctx.Org, name, ct)) is { } foundMcp)
            {
                if (!foundMcp.Spec.ModelVisible)
                    return Reply(cmd, ToolOutcome.Refused, $"Tool '{name}' is restricted to interactive app requests and cannot be called directly by the model.", room);
                tool = new McpDynamicTool(foundMcp.Server, foundMcp.Spec);
            }
            else if (DeviceMcpNaming.IsDeviceMcpToolName(name))
            {
                var (deviceMcpTool, deviceMcpErr) = await DeviceMcpDynamicTool.ResolveForTurnAsync(cmd.Call, ctx, services, ct);
                if (deviceMcpErr is not null || deviceMcpTool is null)
                    return Reply(cmd, ToolOutcome.Failed, deviceMcpErr ?? NodeAccess.PrivateRoomOnlyRefusal, room);
                tool = deviceMcpTool;
            }
            else if (name.StartsWith(Devices.BridgeMcpDynamicTool.Prefix, StringComparison.Ordinal)
                && await Devices.BridgeMcpDynamicTool.FindToolAsync(name, ctx, services, ct) is { } foundBridgeMcp)
            {
                tool = foundBridgeMcp;
            }
            else
            {
                return Reply(cmd, ToolOutcome.Refused, $"There is no tool named '{name}'.", room);
            }
            call.Budget = Budget(tool.Definition, cmd);
            if (!IsJsonObject(cmd.Call.ArgumentsJson))
                return Reply(cmd, ToolOutcome.Refused, "The arguments were not a JSON object. Send the call again with valid JSON.", room);

            var def = tool.Definition;
            var claimed = def.Effect != ToolEffect.Read;
            var runId = ToolRun.IdFor(cmd.TurnId, cmd.Call.CallId);

            // A redelivery of a call that already started is answered from its run, before anything is checked
            // again: the run may itself have changed what the approval or the deadline would say now.
            if (claimed && await EarlierAnswerAsync(store, runId, def.Name, room, cmd, ct) is { } earlier)
                return earlier;

            var need = await tool.ApprovalNeededAsync(cmd.Call, ctx, services, ct);
            // The tool declined the call: answered as failed, approved or not, before any card or claim.
            if (need?.Failure is { } failure)
                return Reply(cmd, ToolOutcome.Failed, failure, room);
            // A destructive tool is approved once: no key, so no card can be widened to cover another call.
            if (need is null && def.Effect == ToolEffect.Destructive)
                need = new ApprovalNeed($"{def.Name} can't be undone.", Scope.Person(ctx.Speaker));

            if (!cmd.Approved)
            {
                if (need is not null)
                    return new ToolApprovalNeeded(cmd.ThreadId, cmd.TurnId, cmd.Step, cmd.Call.CallId, need.Reason, need.Target.ToString(),
                        need.TurnKey, need.StandingKey, need.StandingLabel, need.TurnLabel);
            }
            else if (need is null || !Scope.TryParse(cmd.ApprovedTarget, out var approved) || approved != need.Target
                     || (cmd.ApprovedKey is { } key && key != KeyOf(need, cmd.ApprovedMode))
                     || (cmd.CardStandingKey is { } shown && shown != need.StandingKey))
            {
                // An approval widened to a key covers only a call the tool still finds under that key, for its own mode; and any approval
                // covers only a call the tool still finds under the standing key its card showed (release-1 Ruling 12), whatever the mode.
                return Reply(cmd, ToolOutcome.Refused, "What this would change is no longer what was approved. Ask again.", room);
            }

            // Only here, with the need found again for exactly what was approved, does the tool learn that a person approved it.
            call.Approved = cmd.Approved;

            if (claimed && clock.GetUtcNow() > cmd.StartBy)
                return Reply(cmd, ToolOutcome.Failed, $"{def.Name} waited too long to start and was not run.", room);

            if (claimed && !await ClaimAsync(store, runId, cmd.ThreadId, def.Name, clock, ct))
            {
                // Another delivery claimed it between our look and our insert.
                return await EarlierAnswerAsync(store, runId, def.Name, room, cmd, ct)
                       ?? Uncertain(cmd, def.Name, room);
            }

            (var reply, running) = await InvokeAsync(tool, cmd, call.Budget, ctx, room, services, settings, clock, logger, ct);

            if (claimed) await FinishAsync(store, runId, cmd.ThreadId, def.Name, reply, clock, logger);
            return reply;
        }
        catch (Exception e)
        {
            // Not the tool's own failure (that is handled in InvokeAsync): the lookup, the claim, or the approval check.
            // The type only: a tool's own code (its approval check) may have thrown it, quoting what it read.
            logger.LogError("Tool call {CallId} ({Tool}) for turn {TurnId} could not be handled ({Error})", cmd.Call.CallId, name, cmd.TurnId,
                e.GetType().Name);
            return Reply(cmd, ToolOutcome.Failed, $"{name} could not be run: something went wrong before it started.", room);
        }
        finally
        {
            if (scope is { } s)
                await ReleaseScopeAsync(s, running, cmd, logger);
        }
    }

    /// <summary>
    /// Disposes the message's scope once nothing uses it. A tool that was given up on (its timeout, or the handler
    /// being stopped) may still be running, and keeps its scope until it ends. Disposal never throws out of here.
    /// </summary>
    private static async Task ReleaseScopeAsync(AsyncServiceScope scope, Task? running, ExecuteTool cmd, ILogger logger)
    {
        if (running is null || running.IsCompleted)
        {
            await DisposeQuietlyAsync(scope, logger);
            return;
        }

        _ = running.ContinueWith(async t =>
        {
            // Its answer has already gone back, so the log is the only place a late failure can be seen.
            // The tool and call id only: never the call's arguments or what the tool returned.
            if (t.IsFaulted)
                logger.LogWarning("Tool {Tool} failed after it was abandoned (call {CallId}, turn {TurnId}): {Error}",
                    cmd.Call.Tool, cmd.Call.CallId, cmd.TurnId, t.Exception?.InnerException?.GetType().Name ?? t.Exception?.GetType().Name);
            await DisposeQuietlyAsync(scope, logger);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }

    private static async Task DisposeQuietlyAsync(AsyncServiceScope scope, ILogger logger)
    {
        try
        {
            await scope.DisposeAsync();
        }
        catch (Exception e)
        {
            logger.LogError(e, "A tool call's service scope could not be disposed");
        }
    }

    /// <summary>
    /// How long this call may run: the shorter of the tool's timeout and the call's budget. With no budget (or a nonsense
    /// one), an ordinary tool gets its timeout and a long tool <see cref="ToolRegistry.DefaultLongBudget"/>.
    /// </summary>
    private static TimeSpan Budget(ToolDefinition def, ExecuteTool cmd)
    {
        var budget = cmd.BudgetSeconds is > 0 and var seconds ? TimeSpan.FromSeconds(seconds)
            : ToolLimits.IsLong(def) ? ToolRegistry.DefaultLongBudget
            : def.Timeout;
        return budget < def.Timeout ? budget : def.Timeout;
    }

    /// <summary>
    /// Runs the tool under its budget. Also returns the tool's own task, which may still be running if it was given up on.
    /// </summary>
    private static async Task<(ToolExecuted Reply, Task? Running)> InvokeAsync(ITool tool, ExecuteTool cmd, TimeSpan budget, TurnContext ctx, Visibility room,
        IServiceProvider services, ToolSettings settings, TimeProvider clock, ILogger logger, CancellationToken ct)
    {
        var def = tool.Definition;
        using var timeout = new CancellationTokenSource(budget, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var callScope = services.GetService<ToolCallScope>();
        callScope?.AttachBudget(new PauseableBudget(timeout, budget, clock));
        using var wsScope = Meshstead.WorkspaceBindings.WorkspaceExecutionContext.PushTurn(
            ctx,
            callScope?.ParentSubagentRunId,
            callScope?.DelegationDepth ?? 0);

        Task<ToolResult>? running = null;
        ToolResult? result;
        try
        {
            running = tool.InvokeAsync(cmd.Call, ctx, services, linked.Token);
            // WaitAsync: a tool that ignores its token is still cut off at the timeout.
            result = await running.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The handler itself was stopped (shutdown, or Wolverine's own execution timeout), not the tool's timeout.
            var content = def.Effect == ToolEffect.Read
                ? $"{def.Name} was stopped before it finished."
                : UncertainText(def.Name);
            return (Reply(cmd, ToolOutcome.Failed, content, room), running);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            // Given up on, a tool that changes things may still finish its change: say so.
            var seconds = budget.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            var content = def.Effect == ToolEffect.Read
                ? $"{def.Name} did not finish within {seconds} seconds."
                : $"{def.Name} did not finish within {seconds} seconds and may still have made its change. Check before trying again.";
            return (Reply(cmd, ToolOutcome.Failed, content, room), running);
        }
        catch (Exception e)
        {
            // Not a sentence of this server's own: it is cleaned as a result is, before it is logged
            // too: the log has the exception's type and the clean message, never the exception (its text or an inner one may quote a key).
            var (clean, _) = await CleanAsync(e.Message, cmd, services, settings, logger);
            var message = Cut(clean, MaxErrorChars);
            logger.LogWarning("Tool {Tool} failed on call {CallId} for turn {TurnId}: {Error}: {Message}", def.Name, cmd.Call.CallId, cmd.TurnId,
                e.GetType().Name, message);
            return (Reply(cmd, ToolOutcome.Failed, message, room), running);
        }

        if (result is null)
            return (Reply(cmd, ToolOutcome.Failed, $"{def.Name} gave no result.", room), running);
        if (result.Visibility is null)
        {
            // Nobody may be shown what it made: its files go with it.
            await ToolOutputChecks.DiscardAsync(result.Outputs, cmd, services);
            return (Reply(cmd, ToolOutcome.Failed, $"{def.Name} gave a result without saying who may see it.", room), running);
        }

        // What it shows besides its text, checked here; only a result that succeeded shows anything. What wasn't shown is
        // said in the text, before its length is checked. The parts take the reply's visibility.
        List<PartOutput> parts = [];
        List<StepImageRef> images = [];
        var notes = "";
        if (result.Outcome != ToolOutcome.Succeeded)
            await ToolOutputChecks.DiscardAsync(result.Outputs, cmd, services);
        else
        {
            try
            {
                (parts, notes, images) = await ToolOutputChecks.CheckAsync(result.Outputs ?? [], cmd, def, services, ct);
            }
            catch (Exception)
            {
                // Stopped while checking (each file's own failure is a note): the result still goes back, showing none of them.
                await ToolOutputChecks.DiscardAsync(result.Outputs, cmd, services);
                parts = [];
                images = [];
                notes = ToolOutputChecks.Unchecked;
            }
        }
        var shown = parts.Count > 0 ? parts : null;
        var stepImages = images.Count > 0 ? images : null;

        var raw = result.Content ?? "";
        if (notes.Length > 0)
            raw = raw + "\n" + notes;
        // Cleaned before anything is cut, kept or sent: no cut can leave half a key, and no copy of it holds one.
        var (text, windowCut) = await CleanAsync(raw, cmd, services, settings, logger);
        var cap = ResultCap(settings, cmd);
        var inlineCap = Math.Min(settings.InlineResultChars, cap);
        var truncated = text.Length > cap || windowCut;
        if (!truncated && text.Length <= inlineCap)
            return (Reply(cmd, result.Outcome, text, result.Visibility) with { Parts = shown, Images = stepImages }, running);

        // Exceeds inline threshold or prompt cap: store full text once in Artifact and keep only a surrogate-safe preview + ContentId on wire/events.
        var totalLength = windowCut ? raw.Length : text.Length;
        var baseReply = Reply(cmd, result.Outcome, "", result.Visibility, truncated: truncated)
            with { Parts = shown, Images = stepImages };
        return (await OffloadAsync(baseReply, text, totalLength, truncated, cmd, ctx, services, settings, cap, clock, logger, ct), running);
    }

    /// <summary>
    /// Stores <paramref name="whole"/> (up to <see cref="ToolSettings.MaxArtifactChars"/>) once in <see cref="Artifact"/> and returns
    /// <paramref name="baseReply"/> carrying only a surrogate-safe preview (<see cref="ToolSettings.PreviewChars"/>), <c>ContentId</c>,
    /// <c>ContentLength</c>, and (when <paramref name="truncated"/>) <c>CutAtChars</c> + cut notice. If saving the artifact fails,
    /// logs only the artifact ID and falls back to inline text so the call still answers.
    /// </summary>
    private static async Task<ToolExecuted> OffloadAsync(ToolExecuted baseReply, string whole, int length, bool truncated, ExecuteTool cmd,
        TurnContext ctx, IServiceProvider services, ToolSettings settings, int cap, TimeProvider clock, ILogger logger, CancellationToken ct)
    {
        var id = ToolRun.IdFor(cmd.TurnId, cmd.Call.CallId);
        var previewCap = Math.Min(settings.PreviewChars, cap);
        try
        {
            var kept = Cut(whole, settings.MaxArtifactChars);
            var artifact = new Artifact
            {
                Id = id,
                OrgId = ctx.Org.Value,
                ThreadId = cmd.ThreadId,
                Kind = Artifact.ToolResult,
                Name = cmd.Call.Tool,
                Scope = baseReply.Scope,
                Text = kept,
                Length = length,
                Cut = kept.Length < length,
                CreatedInTurn = cmd.TurnId,
                CreatedAt = clock.GetUtcNow(),
            };
            await services.GetRequiredService<ArtifactStore>().SaveAsync(artifact, ct);
            var preview = Cut(whole, previewCap);
            var content = truncated
                ? $"{preview}\n{CutNotice(cap, artifact)}"
                : preview;
            return baseReply with
            {
                Content = content,
                ContentId = artifact.Id,
                ContentLength = length,
                CutAtChars = truncated ? cap : null,
            };
        }
        catch (Exception)
        {
            // The id only: never the result, nor an exception that might quote it.
            if (truncated)
                logger.LogError("Artifact {ArtifactId} could not be saved; its result is answered cut, without it", id);
            else
                logger.LogError("Artifact {ArtifactId} could not be saved; its result is answered inline, without it", id);
            var fallbackContent = truncated
                ? $"{Cut(whole, cap)}\n{CutNotice(cap, null)}"
                : whole;
            return baseReply with
            {
                Content = fallbackContent,
                ContentId = null,
                ContentLength = null,
                CutAtChars = null,
            };
        }
    }

    /// <summary>
    /// The least a cut window keeps clear of: past <see cref="ToolSettings.MaxArtifactChars"/> this much more is scanned, and when the
    /// window was cut this much of its clean end is dropped. Raised to the longest spelling of any held secret.
    /// </summary>
    private const int ScanMargin = 4_096;

    /// <summary>
    /// The one place a tool's answer is made fit to keep and to show a model, before it is cut, stored, spilled or sent back
    /// (<see cref="AnswerText.Clean"/>). The held secrets are listed now (<see cref="IKnownSecrets"/>, each source at its own
    /// <see cref="IKnownSecrets.ContentFloor"/>), so one saved or used during the call is included. Only a window is scanned: the first
    /// <see cref="ToolSettings.MaxArtifactChars"/> characters and a margin (<see cref="ScanMargin"/>, or the longest spelling of a held
    /// secret); nothing past <see cref="ToolSettings.MaxArtifactChars"/> was ever kept. When the window was cut, a secret across its
    /// end was scanned only in part, so the clean text's last margin characters go too, and the answer says it was cut
    /// (<c>Cut</c>). When the secrets can't be listed, or the scan fails, the text is <see cref="SecretForms.Unchecked"/> and the
    /// outcome stays: the rule a call's arguments follow (<see cref="SecretForms.NotChecked"/>). The log says how many were taken out,
    /// and an error's type: never a value, never an exception that could quote one.
    /// </summary>
    private static async Task<(string Text, bool Cut)> CleanAsync(string text, ExecuteTool cmd, IServiceProvider services, ToolSettings settings,
        ILogger logger)
    {
        HeldSecrets? held;
        try
        {
            var listed = new List<string>();
            // Not the handler's token: a call that ran answers even while the handler is being stopped (FinishAsync).
            foreach (var source in services.GetServices<IKnownSecrets>()) listed.AddRange(source.ForContent(await source.ListAsync(CancellationToken.None)));
            held = HeldSecrets.Of(listed);
        }
        catch (Exception e)
        {
            logger.LogWarning("The held secrets could not be listed for the answer of tool call {CallId} ({Tool}) for turn {TurnId} ({Error}); it is not shown",
                cmd.Call.CallId, cmd.Call.Tool, cmd.TurnId, e.GetType().Name);
            held = null;
        }
        var margin = Math.Max(ScanMargin, held?.LongestSpelling ?? 0);
        var scanned = Cut(text, settings.MaxArtifactChars + margin);
        var cut = scanned.Length < text.Length;
        try
        {
            var clean = AnswerText.Clean(scanned, held, out var removed, out var masked);
            if (cut) clean = Cut(clean, Math.Max(0, clean.Length - margin));
            if (removed + masked > 0)
                logger.LogInformation("The answer of tool call {CallId} ({Tool}) for turn {TurnId} had {Held} held secret(s) and {Shapes} key shape(s) taken out",
                    cmd.Call.CallId, cmd.Call.Tool, cmd.TurnId, removed, masked);
            return (clean, cut);
        }
        catch (Exception e)
        {
            logger.LogError("The answer of tool call {CallId} ({Tool}) for turn {TurnId} could not be checked for keys ({Error}); it is not shown",
                cmd.Call.CallId, cmd.Call.Tool, cmd.TurnId, e.GetType().Name);
            return (SecretForms.Unchecked, cut);
        }
    }

    /// <summary>
    /// How long this call's result may be: the tools module's own cap, or the smaller one the turn sent for the model's window
    /// (<see cref="ExecuteTool.MaxResultChars"/>), never more than the module's and never less than 1.
    /// </summary>
    internal static int ResultCap(ToolSettings settings, ExecuteTool cmd) =>
        Math.Max(1, Math.Min(settings.MaxResultChars, cmd.MaxResultChars ?? int.MaxValue));

    /// <summary>What ends a cut result: where it was cut and, when it was kept, the artifact that holds it.</summary>
    private static string CutNotice(int cap, Artifact? kept)
    {
        static string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);
        var at = $"Result cut at {N(cap)} characters.";
        if (kept is null) return $"[{at}]";
        return kept.Cut
            ? $"[{at} The first {N(kept.Text.Length)} of its {N(kept.Length)} characters are saved as artifact {kept.Id}.]"
            : $"[{at} All {N(kept.Length)} characters are saved as artifact {kept.Id}.]";
    }

    /// <summary>
    /// Records that this call has started. The insert is unique, and committed on its own before the tool runs,
    /// so of two deliveries of the same call only one gets true.
    /// </summary>
    private static async Task<bool> ClaimAsync(IDocumentStore store, string runId, Guid threadId, string tool, TimeProvider clock, CancellationToken ct)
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

    /// <summary>
    /// The answer for a call that has already started: its stored reply, or (when it has none) that it may or may
    /// not have finished. Null when the call has not started.
    /// </summary>
    private static async Task<ToolExecuted?> EarlierAnswerAsync(IDocumentStore store, string runId, string tool, Visibility room,
        ExecuteTool cmd, CancellationToken ct)
    {
        await using var query = store.QuerySession();
        var run = await query.LoadAsync<ToolRun>(runId, ct);
        if (run is null) return null;
        return run.Reply ?? Uncertain(cmd, tool, room);
    }

    private static async Task FinishAsync(IDocumentStore store, string runId, Guid threadId, string tool, ToolExecuted reply, TimeProvider clock, ILogger logger)
    {
        try
        {
            await using var session = store.LightweightSession();
            var run = await session.LoadAsync<ToolRun>(runId) ?? new ToolRun { Id = runId, ThreadId = threadId, Tool = tool, StartedAt = clock.GetUtcNow() };
            run.ThreadId ??= threadId;
            run.FinishedAt = clock.GetUtcNow();
            run.Reply = reply;
            session.Store(run);
            // Not the handler's token: a call that ran must record its answer even while the handler is being stopped.
            await session.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            // The answer still goes back; a later delivery would then be told the call may or may not have finished.
            logger.LogError("The answer of tool call {RunId} ({Tool}) could not be stored ({Error})", runId, tool, e.GetType().Name);
        }
    }

    private static ToolExecuted Uncertain(ExecuteTool cmd, string tool, Visibility room) =>
        Reply(cmd, ToolOutcome.Failed, UncertainText(tool), room);

    private static string UncertainText(string tool) =>
        $"{tool} may or may not have finished: it was interrupted. Check before trying again.";

    /// <summary>
    /// The answer, on every path. Its visibility is the tool's own plus the tags of what the turn has read: a result can
    /// echo its arguments, and they came from that. A turn that has read something private narrows it on the way out
    /// (<see cref="NarrowedAsync"/>).
    /// </summary>
    private static ToolExecuted Reply(ExecuteTool cmd, ToolOutcome outcome, string content, Visibility own, bool truncated = false) =>
        With(new(cmd.ThreadId, cmd.TurnId, cmd.Step, cmd.Call.CallId, outcome, content, "", truncated), own);

    /// <summary><paramref name="done"/> with <paramref name="visibility"/>. Everything else, its parts included, is kept.</summary>
    private static ToolExecuted With(ToolExecuted done, Visibility visibility) => done with
    {
        Scope = visibility.Scope.ToString(),
    };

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

    /// <summary>At most <paramref name="max"/> characters of <paramref name="text"/>, never ending on half of a surrogate pair.</summary>
    private static string Cut(string text, int max) => text.Length <= max ? text : text[..TextCuts.End(text, max)];
}
