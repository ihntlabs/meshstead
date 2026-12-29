using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Delivery;
using Meshstead.Devices;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.WorkspaceBindings;
using Microsoft.Extensions.Logging;
using Wolverine;

namespace Meshstead.Turns;

/// <summary>
/// Executes a bridged external CLI agent turn (<see cref="AgentRuntimeKind.ExternalAcp"/>) over <c>/hubs/node</c>:
/// either a personal laptop agent (<see cref="AgentDefinition.OwnerPersonId"/> set) in a private 1:1 room,
/// or an org-shared headless <see cref="NodeDeviceKind.WorkspaceHost"/> agent (<see cref="AgentDefinition.OwnerPersonId"/> null)
/// in a scoped shared room.
/// Re-verifies Wall-1 eligibility, streams scrubbed deltas/tools/plans/dual-surface permission requests,
/// routes ephemeral loopback Meshstead MCP calls through <see cref="ILoopbackMcpToolExecutor"/>,
/// commits the reply and <see cref="ExternalAgentSession"/> mapping on completion, and resolves local permission races
/// without ever publishing <c>ExecuteTool</c> or <c>DecideNext</c>.
/// </summary>
public static class RunExternalAgentTurnHandler
{
    public const int MaxFallbackHistoryChars = 8_000;
    public const int FallbackHistoryMessages = 20;

    internal sealed record TurnSnapshot(
        LoadedTurn Loaded,
        UserDevice? Device);

    internal sealed record ExternalTurnOps(
        Func<Guid, Guid, CancellationToken, Task<TurnSnapshot?>> LoadAsync,
        Func<Guid, Guid, Func<TurnRecord?, bool>, Func<IList<object>, ConversationThread?, TurnRecord?, List<object>, List<(object Message, DateTimeOffset At)>, ValueTask>, CancellationToken, Task<bool>> WriteAsync,
        Func<TurnContext, string, string, CancellationToken, Task<ApprovalOutcome>> DecideLocalPermissionAsync,
        Func<ApprovalOutcome, Task> AnnounceApprovalAsync,
        Func<TurnContext, OrgSnapshot, Guid, CancellationToken, Task<string>> ReadRecentHistoryAsync,
        Func<CancellationToken, Task<HeldSecrets?>> LoadSecretsAsync,
        INodeBridge NodeBridge,
        ITurnNotifier Notifier,
        IExternalAgentSessionAccess ExternalSessions,
        IWorkspaceBindingReader WorkspaceBindings,
        TurnSettings Settings,
        TimeProvider Clock,
        ILogger Logger,
        TimeSpan? HeartbeatInterval = null,
        ILoopbackMcpToolExecutor? LoopbackExecutor = null,
        Func<Guid, Guid, IReadOnlyList<TurnPartAdded>, CancellationToken, Task<IReadOnlyList<AppendedPart>>>? AppendPartsAsync = null,
        Func<Guid, Guid, DateTimeOffset, CancellationToken, Task<bool>>? HeartbeatLeaseAsync = null);

    public static async Task Handle(
        RunExternalAgentTurn cmd,
        IDocumentStore store,
        IOrgSnapshotSource snapshots,
        ITurnNotifier notifier,
        TurnWriter writer,
        TurnSettings settings,
        INodeBridge nodeBridge,
        TimeProvider clock,
        ILogger<RunExternalAgentTurn> logger,
        CancellationToken ct,
        IExternalAgentSessionAccess? externalSessions = null,
        IWorkspaceBindingReader? workspaceBindings = null,
        IEnumerable<IKnownSecrets>? secretSources = null,
        TurnDrainCoordinator? drain = null,
        ILoopbackMcpToolExecutor? loopbackExecutor = null)
    {
        IDisposable? drainLease = null;
        if (drain is not null && !drain.TryEnterStep(out drainLease))
        {
            logger.LogInformation("Deferring external ACP turn {TurnId} for thread {ThreadId} because shutdown drain is active.", cmd.TurnId, cmd.ThreadId);
            return;
        }

        using (drainLease)
        {
            var ops = new ExternalTurnOps(
                LoadAsync: async (threadId, turnId, token) =>
                {
                    var loaded = await TurnLoader.LoadAsync(store, snapshots, threadId, turnId, token);
                    if (loaded is null) return null;
                    UserDevice? device = null;
                    if (loaded.Agent.External is { } ext)
                    {
                        await using var q = store.QuerySession();
                        var devices = new UserDeviceStore(q);
                        device = loaded.Agent.OwnerPersonId is null
                            ? await devices.FindActiveWorkspaceHostAsync(loaded.Context.Org.Value, ext.DeviceId, token)
                            : await devices.FindOwnedAsync(loaded.Context.Org.Value, loaded.Context.Speaker.Value, ext.DeviceId, token);
                    }
                    return new TurnSnapshot(loaded, device);
                },
                WriteAsync: (threadId, turnId, guard, body, token) =>
                    writer.WriteAsync(threadId, turnId, guard, async w =>
                    {
                        var events = new List<object>();
                        var outboxMessages = new List<object>();
                        var scheduledMessages = new List<(object Message, DateTimeOffset At)>();
                        await body(events, w.Stream.Aggregate, w.Record, outboxMessages, scheduledMessages);
                        foreach (var ev in events)
                            w.Stream.AppendOne(ev);
                        foreach (var msg in outboxMessages)
                            await w.Outbox.PublishAsync(msg);
                        foreach (var (msg, at) in scheduledMessages)
                            await w.Outbox.ScheduleAsync(msg, at);
                    }, token),
                DecideLocalPermissionAsync: async (ctx, callId, localMode, token) =>
                {
                    var granted = localMode != "deny";
                    var mode = string.Equals(localMode, "turn", StringComparison.OrdinalIgnoreCase)
                        ? ApprovalMode.Turn
                        : ApprovalMode.Once;
                    return await Approvals.DecideAsync(writer, settings, clock, ctx.Thread.Value, ctx.Turn.Value, callId, async scene =>
                    {
                        if (!string.Equals(scene.Approval.Target, AcpApprovals.Target, StringComparison.Ordinal))
                            return new ApprovalVerdict(ApprovalAnswer.NotFound);
                        if (granted)
                            return new ApprovalVerdict(ApprovalAnswer.Decided, ApprovalDecision.Grant(ctx.Speaker.Value, mode));
                        var name = await scene.NameOfAsync(ctx.Speaker.Value);
                        return new ApprovalVerdict(ApprovalAnswer.Decided, ApprovalDecision.Decline(ctx.Speaker.Value, "denied", Approvals.Declined(name)));
                    }, token);
                },
                AnnounceApprovalAsync: outcome => Approvals.AnnounceAsync(outcome, store, notifier, logger),
                ReadRecentHistoryAsync: async (ctx, org, excludeMessageId, token) =>
                {
                    await using var q = store.QuerySession();
                    var history = await new MartenConversationReader(q).ReadAsync(ctx.Thread, ctx.Audience, org, FallbackHistoryMessages, token);
                    return FormatHistory(history, excludeMessageId);
                },
                LoadSecretsAsync: token => LoadHeldSecretsAsync(secretSources, logger, token),
                NodeBridge: nodeBridge,
                Notifier: notifier,
                ExternalSessions: externalSessions ?? NoExternalAgentSessionAccess.Instance,
                WorkspaceBindings: workspaceBindings ?? NoWorkspaceBindingReader.Instance,
                Settings: settings,
                Clock: clock,
                Logger: logger,
                LoopbackExecutor: loopbackExecutor,
                AppendPartsAsync: async (threadId, turnId, parts, token) =>
                {
                    var appended = new List<JasperFx.Events.IEvent>();
                    var wrote = await writer.WriteAsync(
                        threadId,
                        turnId,
                        r => r is { Status: TurnStatus.Started },
                        w =>
                        {
                            appended = [];
                            foreach (var part in parts)
                            {
                                w.Stream.AppendOne(part);
                                appended.Add(w.Stream.Events[^1]);
                            }
                            return ValueTask.CompletedTask;
                        },
                        token);
                    if (!wrote)
                        return [];
                    return appended.Select(e => new AppendedPart((TurnPartAdded)e.Data, e.Version)).ToList();
                },
                HeartbeatLeaseAsync: (threadId, turnId, at, token) => TurnLease.HeartbeatAsync(store, threadId, turnId, at, token));

            await ExecuteCoreAsync(cmd, ops, ct);
        }
    }

    internal static async Task ExecuteCoreAsync(RunExternalAgentTurn cmd, ExternalTurnOps ops, CancellationToken ct)
    {
        TurnSnapshot? snapshot;
        try
        {
            snapshot = await ops.LoadAsync(cmd.ThreadId, cmd.TurnId, ct);
        }
        catch (TurnCannotRunException e)
        {
            await FailQuietlyAsync(cmd, ops, null, "The agent", TurnNotices.FailureMessage("The agent"), e.Message, ct);
            return;
        }

        if (snapshot is null)
            return;

        var loaded = snapshot.Loaded;
        if (loaded.Record.Status != TurnStatus.Started)
            return;

        var ctx = loaded.Context;
        var agent = loaded.Agent;
        var orgDoc = loaded.Organization;
        var room = loaded.Room;
        var external = agent.External;

        // Re-verify Wall 1 before touching NodeBridge.
        var refusal = ValidateWall1(ctx, agent, external, orgDoc, room, loaded.Speaker, snapshot.Device);
        if (refusal is not null)
        {
            await FailTurnAsync(cmd, ops, ctx, refusal, refusal, ct);
            return;
        }

        var isWorkspaceHostAgent = agent.OwnerPersonId is null;

        // Fail clearly if a personal paired device is explicitly paused right now.
        if (!isWorkspaceHostAgent)
        {
            var available = ops.NodeBridge.GetAvailableDevices(ctx.Org.Value, ctx.Speaker.Value);
            var liveDevice = available.FirstOrDefault(d => d.DeviceId == external!.DeviceId);
            if (liveDevice is { Paused: true })
            {
                var msg = $"{external!.DeviceName} is paused — resume it on your workstation to chat with @{agent.DisplayName}.";
                await FailTurnAsync(cmd, ops, ctx, msg, "device_paused", ct);
                return;
            }
        }

        var held = await ops.LoadSecretsAsync(ct);
        string Scrub(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            var stripped = InvisibleUnicode.Sanitize(text);
            var cleaned = SecretForms.ScrubContent(stripped, held, out _);
            return InvisibleUnicode.Sanitize(cleaned);
        }

        var existingSession = await ops.ExternalSessions.GetAsync(ctx.Org.Value, ctx.Thread.Value, agent.Id, external!.DeviceId, ct);
        var targetWorkspaceKey = isWorkspaceHostAgent
            ? WorkspaceKey.ForRoom(ctx.Room.Value)
            : WorkspaceKey.ForPerson(ctx.Speaker.Value, agent.Id);
        var binding = await ops.WorkspaceBindings.GetAsync(ctx.Org.Value, targetWorkspaceKey, ct);

        string? boundRootAlias = null;
        var boundMode = 0; // WsTargetMode.Direct
        string? worktreeBranch = null;
        string? workspaceKey = null;
        var bindingMatches = binding is not null
            && binding.DeviceId == external.DeviceId
            && binding.TargetKind != WorkspaceTargetKind.ManagedSandbox
            && (isWorkspaceHostAgent
                ? binding.RoomId == ctx.Room.Value
                : binding.OwnerPersonId == ctx.Speaker.Value);
        if (bindingMatches)
        {
            boundRootAlias = binding!.RootAlias;
            boundMode = binding.TargetKind switch
            {
                WorkspaceTargetKind.NodeWorktree => 1, // WsTargetMode.Worktree
                WorkspaceTargetKind.NodeClone => 2,    // WsTargetMode.Clone
                _ => 0,                                // WsTargetMode.Direct
            };
            worktreeBranch = binding.WorktreeBranch;
            workspaceKey = binding.WorkspaceKey;
        }

        var rawHistory = await ops.ReadRecentHistoryAsync(ctx, loaded.Org, loaded.Trigger.Id, ct);
        var fallbackSummary = Truncate(Scrub(rawHistory), MaxFallbackHistoryChars);
        var autoApproveAll = !isWorkspaceHostAgent && loaded.Thread?.IsYoloActive(ctx.Speaker.Value, ops.Clock.GetUtcNow()) == true;
        var promptText = Scrub(loaded.Trigger.Text);

        var eventGate = new SemaphoreSlim(1, 1);
        var nextStep = Math.Max(0, loaded.Record.Step);
        var requestedPermissions = new HashSet<string>(StringComparer.Ordinal);
        var audience = ctx.Audience.Select(p => p.Value).Order().ToList();
        var triggerId = loaded.Trigger.Id;

        IReadOnlyList<NodeAcpLoopbackToolSpecInfo>? loopbackSpecs = null;
        Func<NodeAcpLoopbackToolCall, CancellationToken, Task<NodeAcpLoopbackToolOutcome>>? onLoopbackToolCall = null;
        if (ops.LoopbackExecutor is { } loopback && orgDoc is not null && external.EnableLoopbackMcp)
        {
            var specs = loopback.BuildToolSpecs(agent, orgDoc);
            if (specs.Count > 0)
            {
                loopbackSpecs = specs;
                var loopbackCallCount = 0;
                onLoopbackToolCall = async (call, callCt) =>
                {
                    var callIndex = Interlocked.Increment(ref loopbackCallCount) - 1;
                    var execResult = await loopback.ExecuteAsync(
                        ctx,
                        agent,
                        orgDoc,
                        call.ToolName,
                        call.ArgumentsJson,
                        callIndex,
                        callCt);

                    if (execResult.Parts is { Count: > 0 })
                    {
                        var stepNum = Interlocked.Increment(ref nextStep);
                        var stamped = execResult.Parts.Select(p => p with { Step = stepNum }).ToList();
                        await eventGate.WaitAsync(callCt);
                        IReadOnlyList<AppendedPart> appendedParts;
                        try
                        {
                            appendedParts = await AppendLoopbackPartsAsync(cmd, ops, stamped, callCt);
                        }
                        finally
                        {
                            eventGate.Release();
                        }

                        foreach (var (part, seq) in appendedParts)
                            await TurnNotices.NotifyAsync(ops.Logger, () => ops.Notifier.TurnPart(ctx, part, seq));
                    }

                    return new NodeAcpLoopbackToolOutcome(execResult.Ok, execResult.ScrubbedText, execResult.IsError);
                };
            }
        }

        var request = new NodeAcpTurnRequest(
            OrgId: ctx.Org.Value,
            OwnerPersonId: ctx.Speaker.Value,
            DeviceId: external.DeviceId,
            Turn: ctx,
            AgentSlug: external.AcpAgentSlug,
            ExistingSessionId: existingSession?.AcpSessionId,
            PromptText: promptText,
            FallbackHistorySummary: string.IsNullOrWhiteSpace(fallbackSummary) ? null : fallbackSummary,
            BoundRootAlias: boundRootAlias,
            BoundMode: boundMode,
            WorktreeBranch: worktreeBranch,
            WorkspaceKey: workspaceKey,
            AutoApproveAll: autoApproveAll,
            LoopbackTools: loopbackSpecs,
            OnLoopbackToolCall: onLoopbackToolCall);

        async ValueTask OnEventAsync(NodeAcpTurnUpdate ev, CancellationToken eventCt)
        {
            await eventGate.WaitAsync(eventCt);
            try
            {
                await HandleStreamEventAsync(ev, cmd, ops, ctx, agent, triggerId, audience, requestedPermissions, () => Interlocked.Increment(ref nextStep), Scrub, eventCt);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                ops.Logger.LogWarning(ex, "Failed handling ACP stream event {Kind} for turn {TurnId}.", ev.Kind, cmd.TurnId);
            }
            finally
            {
                eventGate.Release();
            }
        }

        var heartbeatInterval = ops.HeartbeatInterval ?? TimeSpan.FromSeconds(Math.Max(15, ops.Settings.Timeout.TotalSeconds / 2));
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeatTask = RunLeaseHeartbeatAsync(cmd, ops, heartbeatInterval, heartbeatCts.Token);

        NodeAcpTurnResult result;
        try
        {
            result = await ops.NodeBridge.InvokeAcpTurnAsync(request, OnEventAsync, ct);
        }
        catch (OperationCanceledException)
        {
            await StopHeartbeatAsync(heartbeatCts, heartbeatTask);
            await StopTurnAsync(cmd, ops, ctx, CancellationToken.None);
            return;
        }
        catch (Exception ex)
        {
            await StopHeartbeatAsync(heartbeatCts, heartbeatTask);
            ops.Logger.LogWarning(ex, "ACP invocation failed for turn {TurnId} on device {DeviceId}.", cmd.TurnId, external.DeviceId);
            var detail = Scrub(ex.Message);
            await FailTurnAsync(cmd, ops, ctx, TurnNotices.FailureMessage(agent.DisplayName), detail, CancellationToken.None);
            return;
        }

        await StopHeartbeatAsync(heartbeatCts, heartbeatTask);

        if (ct.IsCancellationRequested
            || string.Equals(result.ErrorCode, "cancelled", StringComparison.OrdinalIgnoreCase)
            || string.Equals(result.ErrorCode, "stopped", StringComparison.OrdinalIgnoreCase)
            || string.Equals(result.StopReason, "cancelled", StringComparison.OrdinalIgnoreCase))
        {
            await StopTurnAsync(cmd, ops, ctx, CancellationToken.None);
            return;
        }

        if (!result.Ok)
        {
            var isOffline = string.Equals(result.ErrorCode, "device_offline", StringComparison.OrdinalIgnoreCase)
                || string.Equals(result.ErrorCode, "DeviceOffline", StringComparison.OrdinalIgnoreCase);
            var userMessage = isOffline
                ? $"{external.DeviceName} is offline — start meshstead-node on your workstation to chat with @{agent.DisplayName}."
                : TurnNotices.FailureMessage(agent.DisplayName);
            var detail = Scrub(result.ErrorMessage ?? result.ErrorCode ?? "External ACP turn failed.");
            await FailTurnAsync(cmd, ops, ctx, userMessage, detail, CancellationToken.None);
            return;
        }

        var finalText = Scrub(result.FinalText ?? "");
        var finalStep = Interlocked.Increment(ref nextStep);
        var now = ops.Clock.GetUtcNow();
        var messageId = Guid.NewGuid();
        var scopeStr = Scope.Room(ctx.Room).ToString();
        var postedOffRecord = false;
        var posted = false;

        var wrote = await ops.WriteAsync(
            cmd.ThreadId,
            cmd.TurnId,
            r => r is { Status: TurnStatus.Started },
            (events, thread, record, _, _) =>
            {
                if (thread is not null && record is not null && thread.StopReason(record) is { } stop)
                {
                    events.Add(new TurnPassed(cmd.TurnId, stop));
                    return ValueTask.CompletedTask;
                }

                postedOffRecord = thread?.OffRecord == true;
                events.Add(new TurnStepDecided(cmd.TurnId, finalStep, triggerId, ctx.Agent.Value, finalText, [], null, now,
                    OrgId: ctx.Org.Value, PersonId: ctx.Speaker.Value != Guid.Empty ? ctx.Speaker.Value : null));
                events.Add(new MessagePosted(
                    messageId,
                    ctx.Thread.Value,
                    ctx.Room.Value,
                    ctx.Org.Value,
                    AuthorKind.Agent,
                    ctx.Agent.Value,
                    finalText,
                    scopeStr,
                    now,
                    cmd.TurnId,
                    InReplyTo: triggerId,
                    OffRecord: postedOffRecord,
                    ActsFor: ctx.Speaker.Value));
                events.Add(new TurnCompleted(cmd.TurnId));
                posted = true;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        if (!wrote || !posted)
            return;

        if (!string.IsNullOrWhiteSpace(result.SessionId))
        {
            var sessionRow = new ExternalAgentSession
            {
                Id = existingSession?.Id ?? Guid.NewGuid(),
                OrgId = ctx.Org.Value,
                OwnerPersonId = ctx.Speaker.Value,
                ThreadId = ctx.Thread.Value,
                AgentId = agent.Id,
                DeviceId = external.DeviceId,
                AcpSessionId = result.SessionId,
                WorkspaceRootAlias = boundRootAlias ?? external.DefaultWorkspaceRootAlias,
                CreatedAt = existingSession?.CreatedAt ?? now,
                UpdatedAt = now,
                Version = existingSession?.Version ?? Guid.Empty,
            };
            try
            {
                await ops.ExternalSessions.SaveAsync(sessionRow, CancellationToken.None);
            }
            catch (Exception ex)
            {
                ops.Logger.LogWarning(ex, "Could not persist ExternalAgentSession for turn {TurnId}.", cmd.TurnId);
            }
        }

        var messageRecord = new MessageRecord
        {
            Id = messageId,
            ThreadId = ctx.Thread.Value,
            RoomId = ctx.Room.Value,
            OrgId = ctx.Org.Value,
            AuthorKind = AuthorKind.Agent,
            AuthorId = ctx.Agent.Value,
            Text = finalText,
            Scope = scopeStr,
            At = now,
            TurnId = cmd.TurnId,
            InReplyTo = triggerId,
            OffRecord = postedOffRecord,
            ActsFor = ctx.Speaker.Value,
        };

        await TurnNotices.NotifyAsync(ops.Logger, () => ops.Notifier.MessagePosted(messageRecord));
        await TurnNotices.NotifyAsync(ops.Logger, () => ops.Notifier.TurnCompleted(ctx));
    }

    private static async Task HandleStreamEventAsync(
        NodeAcpTurnUpdate ev,
        RunExternalAgentTurn cmd,
        ExternalTurnOps ops,
        TurnContext ctx,
        AgentDefinition agent,
        Guid triggerId,
        List<Guid> audience,
        HashSet<string> requestedPermissions,
        Func<int> nextStep,
        Func<string, string> scrub,
        CancellationToken ct)
    {
        switch (ev.Kind)
        {
            case "text_delta":
                if (!string.IsNullOrEmpty(ev.Text))
                    await TurnNotices.NotifyAsync(ops.Logger, () => ops.Notifier.Delta(ctx, scrub(ev.Text)));
                break;

            case "thought_delta":
                // ITurnNotifier has no separate reasoning-delta event.
                break;

            case "tool_started":
                if (!string.IsNullOrWhiteSpace(ev.ToolCallId))
                {
                    var label = scrub(string.IsNullOrWhiteSpace(ev.ToolTitle) ? "tool" : ev.ToolTitle);
                    await TurnNotices.NotifyAsync(ops.Logger, () => ops.Notifier.ToolStarted(ctx, ev.ToolCallId, label));
                }
                break;

            case "tool_updated":
                if (!string.IsNullOrWhiteSpace(ev.ToolCallId) && TryMapToolOutcome(ev.ToolStatus, out var outcome))
                    await TurnNotices.NotifyAsync(ops.Logger, () => ops.Notifier.ToolFinished(ctx, ev.ToolCallId, outcome));
                break;

            case "plan":
                if (ev.Plan is not null)
                {
                    var tasks = new List<ChecklistItem>(ev.Plan.Count);
                    for (var i = 0; i < ev.Plan.Count; i++)
                    {
                        var item = ev.Plan[i];
                        var status = ChecklistStatus.Normalize(item.Status) ?? ChecklistStatus.Pending;
                        var title = Truncate(scrub(item.Content ?? "").Trim(), 240);
                        if (title.Length == 0) continue;
                        tasks.Add(new ChecklistItem($"acp-{i + 1}", title, status));
                    }

                    var now = ops.Clock.GetUtcNow();
                    var wrote = await ops.WriteAsync(
                        cmd.ThreadId,
                        cmd.TurnId,
                        r => r is { Status: TurnStatus.Started },
                        (events, _, _, _, _) =>
                        {
                            events.Add(new TurnChecklistUpdated(cmd.TurnId, ctx.Agent.Value, tasks, now, [.. audience]));
                            return ValueTask.CompletedTask;
                        },
                        ct);
                    if (wrote)
                        await TurnNotices.NotifyAsync(ops.Logger, () => ops.Notifier.ChecklistUpdated(ctx, tasks));
                }
                break;

            case "permission_request":
                if (ev.Permission is { } perm && !string.IsNullOrWhiteSpace(perm.PermissionId))
                {
                    var stepNum = nextStep();
                    var permKind = string.IsNullOrWhiteSpace(perm.Kind) ? "action" : scrub(perm.Kind).Trim();
                    var permTitle = scrub(string.IsNullOrWhiteSpace(perm.ToolTitle) ? $"Allow {permKind}" : perm.ToolTitle).Trim();
                    var summaryJson = JsonSerializer.Serialize(new
                    {
                        title = permTitle,
                        kind = permKind,
                        options = perm.Options.Select(o => new
                        {
                            optionId = scrub(o.OptionId),
                            name = scrub(o.Name),
                            kind = scrub(o.Kind),
                        }).ToList(),
                    });
                    var toolName = $"acp:{permKind}";
                    var now = ops.Clock.GetUtcNow();
                    ApprovalRequested? asked = null;

                    var wrote = await ops.WriteAsync(
                        cmd.ThreadId,
                        cmd.TurnId,
                        r => r is { Status: TurnStatus.Started },
                        (events, _, _, outboxMessages, scheduledMessages) =>
                        {
                            asked = new ApprovalRequested(
                                cmd.TurnId,
                                stepNum,
                                perm.PermissionId,
                                ctx.Agent.Value,
                                toolName,
                                summaryJson,
                                ctx.Speaker.Value,
                                AcpApprovals.Target,
                                [.. audience],
                                permTitle,
                                now + ops.Settings.ApprovalLifetime,
                                now,
                                AcpApprovals.TurnKey,
                                StandingKey: null,
                                StandingLabel: null,
                                AcpApprovals.TurnLabel);

                            events.Add(new TurnStepDecided(
                                cmd.TurnId,
                                stepNum,
                                triggerId,
                                ctx.Agent.Value,
                                null,
                                [new RequestedCall(perm.PermissionId, toolName, summaryJson)],
                                null,
                                now,
                                OrgId: ctx.Org.Value,
                                PersonId: ctx.Speaker.Value != Guid.Empty ? ctx.Speaker.Value : null));
                            events.Add(asked);
                            outboxMessages.Add(new RequestDelivery(
                                ctx.Org.Value,
                                ctx.Speaker.Value,
                                ctx.Room.Value,
                                ctx.Thread.Value,
                                $"approval:{cmd.TurnId:N}:{perm.PermissionId}",
                                DeliveryKind.ApprovalRequested,
                                TurnId: cmd.TurnId,
                                CallId: perm.PermissionId));
                            scheduledMessages.Add((
                                new ExpireApproval(cmd.ThreadId, cmd.TurnId, perm.PermissionId),
                                asked.ExpiresAt));
                            return ValueTask.CompletedTask;
                        },
                        ct);

                    if (wrote && asked is not null)
                    {
                        requestedPermissions.Add(perm.PermissionId);
                        await TurnNotices.NotifyAsync(ops.Logger, () => ops.Notifier.ApprovalRequested(ctx, PendingApproval.From(asked)));
                    }
                }
                break;

            case "permission_resolved_locally":
                if (ev.Permission?.PermissionId is { } resolvedId
                    && !string.IsNullOrWhiteSpace(resolvedId)
                    && (requestedPermissions.Contains(resolvedId) || requestedPermissions.Count == 0))
                {
                    var localMode = ev.LocallyGranted == true
                        ? (string.Equals(ev.LocalMode, "turn", StringComparison.OrdinalIgnoreCase) ? "turn" : "once")
                        : "deny";
                    var approvalOutcome = await ops.DecideLocalPermissionAsync(ctx, resolvedId, localMode, ct);
                    if (approvalOutcome.Decision is not null)
                        await ops.AnnounceApprovalAsync(approvalOutcome);
                }
                break;
        }
    }

    internal static string? ValidateWall1(
        TurnContext ctx,
        AgentDefinition agent,
        ExternalAgentConfig? external,
        Organization? org,
        Room? room,
        Person? speaker,
        UserDevice? device)
    {
        if (agent.Runtime != AgentRuntimeKind.ExternalAcp || external is null)
            return "This agent is not configured as a bridged external ACP agent.";

        // Branch 1: Personal laptop ACP agent (100% owner-locked to Private 1:1).
        if (agent.OwnerPersonId is not null)
        {
            if (agent.OwnerPersonId != ctx.Speaker.Value)
                return "Personal bridged device agents can only be used by their owner.";

            if (org is not { AllowPersonalDevices: true, AllowExternalNodeAgents: true })
                return "External bridged device agents are disabled for this organization.";

            if (room is not { Kind: RoomKind.Private, Archived: false, Gone: false, DeletingAt: null })
                return "Personal bridged device agents can only be used in your private 1-on-1 chat.";

            if (device is null || device.Kind != NodeDeviceKind.Personal)
                return $"{external.DeviceName} is unavailable or revoked.";

            if (!NodeAccess.IsEligibleTurn(ctx, room, speaker, org, parentSubagentRunId: null, delegationDepth: 0, device))
                return "Personal bridged device agents can only run direct interactive turns in your private 1-on-1 chat.";

            return null;
        }

        // Branch 2: Org-shared headless WorkspaceHost ACP agent (scoped shared rooms only).
        if (org is not { AllowWorkspaceHosts: true, AllowExternalNodeAgents: true })
            return WorkspaceHostAccess.DisabledRefusal;

        if (device is null || device.Kind != NodeDeviceKind.WorkspaceHost || device.OrgId != org.Id || !device.IsActive)
            return $"{external.DeviceName} is unavailable or revoked.";

        if (room is { Kind: RoomKind.Private })
            return WorkspaceHostAccess.PrivateRoomRefusal;

        if (!WorkspaceHostAccess.IsTurnAllowed(ctx, room, device.HostScope))
            return WorkspaceHostAccess.RoomNotAllowedRefusal;

        return null;
    }

    private static async Task<IReadOnlyList<AppendedPart>> AppendLoopbackPartsAsync(
        RunExternalAgentTurn cmd,
        ExternalTurnOps ops,
        IReadOnlyList<TurnPartAdded> parts,
        CancellationToken ct)
    {
        if (ops.AppendPartsAsync is not null)
            return await ops.AppendPartsAsync(cmd.ThreadId, cmd.TurnId, parts, ct);

        var wrote = await ops.WriteAsync(
            cmd.ThreadId,
            cmd.TurnId,
            r => r is { Status: TurnStatus.Started },
            (events, _, _, _, _) =>
            {
                foreach (var part in parts)
                    events.Add(part);
                return ValueTask.CompletedTask;
            },
            ct);

        return wrote ? parts.Select(p => new AppendedPart(p, 0)).ToList() : [];
    }

    private static async Task RunLeaseHeartbeatAsync(RunExternalAgentTurn cmd, ExternalTurnOps ops, TimeSpan interval, CancellationToken ct)
    {
        if (interval <= TimeSpan.Zero || ops.HeartbeatLeaseAsync is null) return;
        try
        {
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (!await ops.HeartbeatLeaseAsync(cmd.ThreadId, cmd.TurnId, ops.Clock.GetUtcNow(), ct))
                    return;
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when the turn completes, fails, or is cancelled.
        }
        catch (Exception ex)
        {
            ops.Logger.LogWarning(ex, "ACP turn lease heartbeat stopped unexpectedly for turn {TurnId}.", cmd.TurnId);
        }
    }

    private static async Task StopHeartbeatAsync(CancellationTokenSource cts, Task heartbeatTask)
    {
        try
        {
            await cts.CancelAsync();
            await heartbeatTask;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task StopTurnAsync(RunExternalAgentTurn cmd, ExternalTurnOps ops, TurnContext ctx, CancellationToken ct)
    {
        var closedApprovals = new List<PendingApproval>();
        var now = ops.Clock.GetUtcNow();
        var scopeStr = Scope.Room(ctx.Room).ToString();

        var wrote = await ops.WriteAsync(
            cmd.ThreadId,
            cmd.TurnId,
            r => r is { Status: TurnStatus.Started },
            (events, thread, _, _, _) =>
            {
                closedApprovals.Clear();
                if (thread is not null)
                {
                    foreach (var pending in thread.PendingApprovals.Values.Where(p => p.TurnId == cmd.TurnId).ToList())
                    {
                        closedApprovals.Add(pending);
                        events.Add(new ApprovalDecided(cmd.TurnId, pending.Step, pending.CallId, false, null, null, StopReasons.Stopped, now));
                        events.Add(new ToolCallCompleted(cmd.TurnId, pending.Step, pending.CallId, ToolOutcome.Denied, Approvals.Stopped, scopeStr, false, now));
                    }
                }
                events.Add(new TurnPassed(cmd.TurnId, StopReasons.Stopped));
                return ValueTask.CompletedTask;
            },
            ct);

        if (wrote)
        {
            foreach (var pending in closedApprovals)
            {
                await TurnNotices.NotifyAsync(ops.Logger, () => ops.Notifier.ApprovalResolved(ctx, pending, false, StopReasons.Stopped, null));
                await TurnNotices.NotifyAsync(ops.Logger, () => ops.Notifier.ToolFinished(ctx, pending.CallId, ToolOutcome.Denied));
            }
        }
    }

    private static Task FailTurnAsync(RunExternalAgentTurn cmd, ExternalTurnOps ops, TurnContext ctx, string userMessage, string detail, CancellationToken ct) =>
        FailQuietlyAsync(cmd, ops, ctx, ctx.Agent.Value, userMessage, detail, ct);

    private static async Task FailQuietlyAsync(RunExternalAgentTurn cmd, ExternalTurnOps ops, TurnContext? ctx, string agentLabel, string userMessage, string detail, CancellationToken ct)
    {
        var closedApprovals = new List<PendingApproval>();
        var now = ops.Clock.GetUtcNow();
        var reason = Truncate(detail, 500);

        var wrote = await ops.WriteAsync(
            cmd.ThreadId,
            cmd.TurnId,
            r => r is { Status: TurnStatus.Started },
            (events, thread, _, _, _) =>
            {
                closedApprovals.Clear();
                if (thread is not null)
                {
                    var scopeStr = ctx is not null ? Scope.Room(ctx.Room).ToString() : Scope.Room(new RoomId(thread.RoomId)).ToString();
                    foreach (var pending in thread.PendingApprovals.Values.Where(p => p.TurnId == cmd.TurnId).ToList())
                    {
                        closedApprovals.Add(pending);
                        events.Add(new ApprovalDecided(cmd.TurnId, pending.Step, pending.CallId, false, null, null, "interrupted", now));
                        events.Add(new ToolCallCompleted(cmd.TurnId, pending.Step, pending.CallId, ToolOutcome.Failed, reason, scopeStr, false, now));
                    }
                }
                events.Add(new TurnFailed(cmd.TurnId, reason));
                return ValueTask.CompletedTask;
            },
            ct);

        if (wrote && ctx is not null)
        {
            foreach (var pending in closedApprovals)
            {
                await TurnNotices.NotifyAsync(ops.Logger, () => ops.Notifier.ApprovalResolved(ctx, pending, false, "interrupted", null));
                await TurnNotices.NotifyAsync(ops.Logger, () => ops.Notifier.ToolFinished(ctx, pending.CallId, ToolOutcome.Failed));
            }
            await TurnNotices.NotifyAsync(ops.Logger, () => ops.Notifier.TurnFailed(ctx, userMessage, detail));
        }
        else if (wrote)
            ops.Logger.LogWarning("External ACP turn {TurnId} ({Agent}) failed before context loaded: {Detail}", cmd.TurnId, agentLabel, detail);
    }

    private static bool TryMapToolOutcome(string? status, out ToolOutcome outcome)
    {
        switch (status?.Trim().ToLowerInvariant())
        {
            case "completed" or "done" or "ok" or "success":
                outcome = ToolOutcome.Succeeded;
                return true;
            case "denied" or "rejected":
                outcome = ToolOutcome.Denied;
                return true;
            case "failed" or "error" or "cancelled" or "canceled":
                outcome = ToolOutcome.Failed;
                return true;
            default:
                outcome = ToolOutcome.Succeeded;
                return false;
        }
    }

    private static string FormatHistory(IReadOnlyList<MessageRecord> history, Guid excludeMessageId)
    {
        var sb = new StringBuilder();
        foreach (var msg in history)
        {
            if (msg.Id == excludeMessageId || string.IsNullOrWhiteSpace(msg.Text)) continue;
            var role = msg.AuthorKind == AuthorKind.Agent ? "Assistant" : "User";
            sb.Append(role).Append(": ").Append(msg.Text.Trim()).Append('\n');
        }
        var text = sb.ToString().Trim();
        return text.Length <= MaxFallbackHistoryChars ? text : text[^MaxFallbackHistoryChars..];
    }

    private static string Truncate(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..maxChars];

    private static async Task<HeldSecrets?> LoadHeldSecretsAsync(IEnumerable<IKnownSecrets>? sources, ILogger logger, CancellationToken ct)
    {
        if (sources is null)
            return HeldSecrets.Of([]);

        var list = sources.ToList();
        if (list.Count == 0)
            return HeldSecrets.Of([]);

        try
        {
            var collected = new List<string>();
            foreach (var source in list)
            {
                var raw = await source.ListAsync(ct);
                collected.AddRange(source.ForContent(raw));
            }
            return HeldSecrets.Of(collected);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not list known secrets for ACP output scrubbing; failing closed.");
            return null;
        }
    }
}
