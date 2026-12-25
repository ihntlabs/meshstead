using System.Text.Json;
using Marten;
using Meshstead.Channels;
using Meshstead.Devices;
using Meshstead.NodeProtocol;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Turns;
using Microsoft.AspNetCore.SignalR;

namespace Meshstead.Web.Devices;

/// <summary>
/// Server-side <see cref="INodeBridge"/> and <see cref="IAcpPermissionCoordinator"/> implementation over
/// <see cref="NodeHub"/> and <see cref="NodeConnectionRegistry"/>.
/// Re-verifies the canonical Wall-1 <see cref="NodeAccess.IsEligibleTurn"/> gate, org kill-switch, pause state, and
/// device ownership/revocation immediately before dispatching any call over the WebSocket.
/// </summary>
public sealed class NodeBridge(
    NodeConnectionRegistry registry,
    IHubContext<NodeHub> hub,
    IDocumentStore store) : INodeBridge, IAcpPermissionCoordinator
{
    public const int MaxAcpTurnTimeoutSeconds = 1800;
    private static readonly TimeSpan ReconnectWaitOnInvoke = TimeSpan.FromSeconds(10);

    public IReadOnlyList<NodeBridgeDevice> GetAvailableDevices(Guid orgId, Guid personId) =>
        registry.GetAvailableDevices(orgId, personId);

    public async Task<NodeBridgeCallResult> InvokeAsync(
        NodeBridgeCallRequest request,
        Func<NodeBridgeStatusUpdate, Task>? onStatus,
        CancellationToken ct)
    {
        string deviceName;

        // Layer 3 Wall-1 enforcement right before hub send: verify room, speaker, org, subagent depth, and device in one batch.
        await using (var query = store.QuerySession())
        {
            var batch = query.CreateBatchQuery();
            var roomRead = batch.Load<Room>(request.Turn.Room.Value);
            var speakerRead = batch.Load<Person>(request.Turn.Speaker.Value);
            var orgRead = batch.Load<Organization>(request.Turn.Org.Value);
            var deviceRead = UserDeviceStore.FindById(batch, request.DeviceId);
            await batch.Execute(ct).ConfigureAwait(false);

            var room = await roomRead.ConfigureAwait(false);
            var speaker = await speakerRead.ConfigureAwait(false);
            var org = await orgRead.ConfigureAwait(false);
            var device = UserDeviceStore.FilterOwned(await deviceRead.ConfigureAwait(false), request.Turn.Org.Value, request.Turn.Speaker.Value);

            if (org is not null && !org.AllowPersonalDevices)
            {
                return new NodeBridgeCallResult(false, "", "OrgDisabled", NodeAccess.OrgDisabledRefusal);
            }

            if (device is null)
            {
                return new NodeBridgeCallResult(false, "", "DeviceNotFound", "The paired device was not found or has been revoked.");
            }

            if (!NodeAccess.IsEligibleTurn(
                    request.Turn,
                    room,
                    speaker,
                    org,
                    parentSubagentRunId: request.ParentSubagentRunId,
                    delegationDepth: request.DelegationDepth,
                    device: device))
            {
                return new NodeBridgeCallResult(false, "", "NotEligibleTurn", NodeAccess.PrivateRoomOnlyRefusal);
            }

            deviceName = device.Name;
        }

        if (registry.IsPaused(request.DeviceId))
        {
            return new NodeBridgeCallResult(
                false,
                "",
                "Paused",
                $"Device '{deviceName}' is currently paused. Resume it in the chat header or Settings → Devices to use local tools.");
        }

        return await DispatchToHubAsync(
            request.DeviceId,
            request.Turn,
            deviceName,
            request.Tool,
            request.CallKey,
            request.ArgumentsJson,
            request.AgentName,
            request.TimeoutSeconds,
            request.DangerWarnings,
            "DeviceOffline",
            "The paired device is currently offline.",
            onStatus,
            ct).ConfigureAwait(false);
    }

    public async Task CancelAsync(Guid deviceId, string callKey, string reason, CancellationToken ct)
    {
        if (registry.TryGetLiveConnectionId(deviceId, out var connectionId))
        {
            try
            {
                await hub.Clients.Client(connectionId)
                    .SendAsync(NodeHubMethods.CancelTool, new NodeCancelRequest(callKey, reason), ct)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cancellation on disconnected socket.
            }
        }

        registry.TryCancelPendingCall(deviceId, callKey, reason);
    }

    public async Task CancelForTurnAsync(Guid turnId, string reason, CancellationToken ct)
    {
        var calls = registry.GetPendingCallsForTurn(turnId);
        foreach (var (deviceId, callKey) in calls)
        {
            await CancelAsync(deviceId, callKey, reason, ct).ConfigureAwait(false);
        }
    }

    public async Task CancelForDeviceAsync(Guid deviceId, string reason, CancellationToken ct)
    {
        var calls = registry.GetPendingCallsForDevice(deviceId);
        if (calls.Count == 0)
        {
            // Still notify the live node via CancelTool so any active CUA desktop lease is revoked immediately on pause.
            await CancelAsync(deviceId, "device-paused", reason, ct).ConfigureAwait(false);
            return;
        }

        foreach (var callKey in calls)
        {
            await CancelAsync(deviceId, callKey, reason, ct).ConfigureAwait(false);
        }
    }

    public IReadOnlyList<LanBridgeDevice> GetAvailableLanBridges(Guid orgId) =>
        registry.GetAvailableLanBridges(orgId);

    public async Task<NodeBridgeCallResult> InvokeLanBridgeAsync(
        LanBridgeCallRequest request,
        Func<NodeBridgeStatusUpdate, Task>? onStatus,
        CancellationToken ct)
    {
        if (!NodeAccess.IsLanBridgeToolName(request.Tool))
        {
            return new NodeBridgeCallResult(
                false,
                "",
                "ToolNotAllowed",
                $"Tool '{request.Tool}' is not permitted on a LAN bridge.");
        }

        string bridgeName;
        await using (var query = store.QuerySession())
        {
            var batch = query.CreateBatchQuery();
            var roomRead = batch.Load<Room>(request.Turn.Room.Value);
            var orgRead = batch.Load<Organization>(request.Turn.Org.Value);
            var bridgeRead = UserDeviceStore.FindById(batch, request.BridgeId);
            var extChannelRead = batch.Query<ChannelMessageLink>()
                .Where(l => l.ThreadId == request.Turn.Thread.Value && l.Direction == ChannelMessageDirection.Inbound)
                .Any();
            await batch.Execute(ct).ConfigureAwait(false);

            var room = await roomRead.ConfigureAwait(false);
            var org = await orgRead.ConfigureAwait(false);
            var bridge = UserDeviceStore.FilterLanBridge(await bridgeRead.ConfigureAwait(false), request.Turn.Org.Value);
            var isExternalChannel = await extChannelRead.ConfigureAwait(false);

            if (org is not null && !org.AllowLanBridges)
                return new NodeBridgeCallResult(false, "", "OrgLanBridgesDisabled", NodeAccess.LanBridgeDisabledRefusal);

            if (bridge is null)
                return new NodeBridgeCallResult(false, "", "BridgeNotFound", "The LAN bridge was not found or has been revoked.");

            if (!NodeAccess.IsLanBridgeEligibleTurn(
                    request.Turn,
                    room,
                    org,
                    bridge,
                    request.ParentSubagentRunId,
                    request.DelegationDepth,
                    isExternalChannel))
            {
                return new NodeBridgeCallResult(
                    false,
                    "",
                    "NotEligibleTurn",
                    $"LAN bridge '{bridge.Name}' is not permitted for this room, job, channel, or subagent context.");
            }

            bridgeName = bridge.Name;
        }

        if (registry.IsPaused(request.BridgeId))
        {
            return new NodeBridgeCallResult(
                false,
                "",
                "Paused",
                $"LAN bridge '{bridgeName}' is currently paused. Resume it in Settings → Integrations → LAN Bridges.");
        }

        return await DispatchToHubAsync(
            request.BridgeId,
            request.Turn,
            bridgeName,
            request.Tool,
            request.CallKey,
            request.ArgumentsJson,
            request.AgentName,
            request.TimeoutSeconds,
            dangerWarnings: null,
            offlineErrorCode: "BridgeOffline",
            offlineMessage: $"LAN bridge '{bridgeName}' is currently offline.",
            onStatus,
            ct).ConfigureAwait(false);
    }

    public async Task<NodeWorkspaceCallResult> InvokeWorkspaceAsync(
        NodeWorkspaceCallRequest request,
        CancellationToken ct)
    {
        if (!NodeWorkspaceToolNames.IsWorkspaceTool(request.Tool))
        {
            return new NodeWorkspaceCallResult(
                Ok: false,
                PayloadJson: "",
                ErrorCode: "tool_not_allowed",
                ErrorMessage: $"Tool '{request.Tool}' is not a valid workspace tool.");
        }

        var keyPersonId = WorkspaceKey.PersonOf(request.WorkspaceKey);
        var keyRoomId = WorkspaceKey.RoomOf(request.WorkspaceKey);
        if (keyPersonId is null && keyRoomId is null)
        {
            return new NodeWorkspaceCallResult(
                Ok: false,
                PayloadJson: "",
                ErrorCode: "invalid_workspace",
                ErrorMessage: "Only personal (p-*) or shared-room (r-*) workspaces can be routed to a paired node.");
        }

        string deviceName;
        await using (var query = store.QuerySession())
        {
            var batch = query.CreateBatchQuery();
            var orgRead = batch.Load<Organization>(request.OrgId);
            var ownerRead = keyPersonId is not null ? batch.Load<Person>(request.OwnerPersonId) : null;
            var targetRoomId = request.Turn?.Room.Value ?? keyRoomId;
            var roomRead = targetRoomId is { } rid ? batch.Load<Room>(rid) : null;
            var deviceRead = UserDeviceStore.FindById(batch, request.DeviceId);
            await batch.Execute(ct).ConfigureAwait(false);

            var org = await orgRead.ConfigureAwait(false);
            var rawDevice = await deviceRead.ConfigureAwait(false);
            var room = roomRead is not null ? await roomRead.ConfigureAwait(false) : null;

            if (rawDevice is not null && rawDevice.Kind == NodeDeviceKind.WorkspaceHost)
            {
                if (keyRoomId is not { } sharedRoomId)
                {
                    return new NodeWorkspaceCallResult(
                        Ok: false,
                        PayloadJson: "",
                        ErrorCode: "invalid_workspace",
                        ErrorMessage: WorkspaceHostAccess.PrivateRoomRefusal);
                }

                var host = UserDeviceStore.FilterWorkspaceHost(rawDevice, request.OrgId);
                if (host is null)
                {
                    return new NodeWorkspaceCallResult(
                        Ok: false,
                        PayloadJson: "",
                        ErrorCode: "device_not_found",
                        ErrorMessage: "The workspace host was not found or has been revoked.");
                }

                // Lifecycle cleanup (stop processes / remove worktree) runs after disable/revoke/unscope,
                // so allow it solely for the two cleanup tools when the host matches the org.
                if (request.IsLifecycleCleanup)
                {
                    if (request.Turn is not null || request.ViewerPersonId is not null || request.IsBackgroundProcessPoll)
                    {
                        return new NodeWorkspaceCallResult(
                            Ok: false,
                            PayloadJson: "",
                            ErrorCode: "unauthorized_context",
                            ErrorMessage: "Workspace host cleanup is not permitted with mixed execution contexts.");
                    }

                    if (request.Tool is not (NodeWorkspaceToolNames.ProcessStopWorkspace or NodeWorkspaceToolNames.WorktreeRemove or NodeWorkspaceToolNames.CloneRemove))
                    {
                        return new NodeWorkspaceCallResult(
                            Ok: false,
                            PayloadJson: "",
                            ErrorCode: "unauthorized_context",
                            ErrorMessage: "Lifecycle cleanup is restricted to ws_process_stop_workspace and ws_worktree_remove.");
                    }
                }
                else
                {
                    if (org is null || !org.AllowWorkspaceHosts)
                    {
                        return new NodeWorkspaceCallResult(
                            Ok: false,
                            PayloadJson: "",
                            ErrorCode: "workspace_hosts_disabled",
                            ErrorMessage: WorkspaceHostAccess.DisabledRefusal);
                    }

                    if (request.RequireDirectAllowed && !org.AllowDirectNodeWorkspaces)
                    {
                        return new NodeWorkspaceCallResult(
                            Ok: false,
                            PayloadJson: "",
                            ErrorCode: "direct_workspaces_disabled",
                            ErrorMessage: "Direct (unsandboxed) node workspaces are disabled by your organization administrator.");
                    }

                    var hostRefusal = ValidateWorkspaceHostCallerContext(request, sharedRoomId, room, host);
                    if (hostRefusal is not null)
                    {
                        return new NodeWorkspaceCallResult(
                            Ok: false,
                            PayloadJson: "",
                            ErrorCode: "unauthorized_context",
                            ErrorMessage: hostRefusal);
                    }
                }

                deviceName = host.Name;
            }
            else
            {
                if (keyPersonId != request.OwnerPersonId)
                {
                    return new NodeWorkspaceCallResult(
                        Ok: false,
                        PayloadJson: "",
                        ErrorCode: "invalid_workspace",
                        ErrorMessage: "Only personal workspaces matching the owner can be routed to a paired device.");
                }

                var owner = ownerRead is not null ? await ownerRead.ConfigureAwait(false) : null;
                var device = UserDeviceStore.FilterOwned(
                    rawDevice,
                    request.OrgId,
                    request.OwnerPersonId);

                if (org is null || !org.AllowPersonalDevices)
                {
                    return new NodeWorkspaceCallResult(
                        Ok: false,
                        PayloadJson: "",
                        ErrorCode: "org_disabled",
                        ErrorMessage: NodeAccess.OrgDisabledRefusal);
                }

                if (request.RequireDirectAllowed && !org.AllowDirectNodeWorkspaces)
                {
                    return new NodeWorkspaceCallResult(
                        Ok: false,
                        PayloadJson: "",
                        ErrorCode: "direct_workspaces_disabled",
                        ErrorMessage: "Direct (unsandboxed) node workspaces are disabled by your organization administrator.");
                }

                if (owner is null || owner.DisabledAt is not null || owner.OrgId != request.OrgId)
                {
                    return new NodeWorkspaceCallResult(
                        Ok: false,
                        PayloadJson: "",
                        ErrorCode: "owner_inactive",
                        ErrorMessage: "The workspace owner account is inactive.");
                }

                if (device is null || device.Kind != NodeDeviceKind.Personal || device.RevokedAt is not null)
                {
                    return new NodeWorkspaceCallResult(
                        Ok: false,
                        PayloadJson: "",
                        ErrorCode: "device_not_found",
                        ErrorMessage: "The paired device was not found or has been revoked.");
                }

                // Strictly enumerated Wall-1 caller contexts (fail-closed default).
                var contextRefusal = ValidateWorkspaceCallerContext(request, room, owner, org, device);
                if (contextRefusal is not null)
                {
                    return new NodeWorkspaceCallResult(
                        Ok: false,
                        PayloadJson: "",
                        ErrorCode: "unauthorized_context",
                        ErrorMessage: contextRefusal);
                }

                deviceName = device.Name;
            }
        }

        if (registry.IsPaused(request.DeviceId))
        {
            return new NodeWorkspaceCallResult(
                Ok: false,
                PayloadJson: "",
                ErrorCode: "device_paused",
                ErrorMessage: $"Device '{deviceName}' is currently paused. Resume it in the chat header or Settings → Devices to use local tools.");
        }

        var timeoutSeconds = ResolveWorkspaceTimeoutSeconds(request.Tool, request.ArgumentsJson);
        var callKey = $"ws-{Guid.NewGuid():N}";
        var hubResult = await DispatchToHubAsync(
            request.DeviceId,
            request.OrgId,
            request.OwnerPersonId,
            request.Turn?.Thread.Value ?? Guid.Empty,
            request.Turn?.Turn.Value ?? Guid.Empty,
            request.Turn?.Room.Value ?? Guid.Empty,
            deviceName,
            request.Tool,
            callKey,
            request.ArgumentsJson,
            request.Turn?.Agent.Value,
            timeoutSeconds,
            dangerWarnings: null,
            offlineErrorCode: "device_offline",
            offlineMessage: $"Device '{deviceName}' is currently offline.",
            onStatus: null,
            waitForReconnect: !request.IsLifecycleCleanup,
            ct).ConfigureAwait(false);

        return new NodeWorkspaceCallResult(
            Ok: hubResult.Ok,
            PayloadJson: hubResult.Content,
            BinaryBytes: hubResult.BinaryData,
            ErrorCode: hubResult.ErrorCode,
            ErrorMessage: hubResult.ErrorMessage);
    }

    public async Task<NodeAcpTurnResult> InvokeAcpTurnAsync(
        NodeAcpTurnRequest request,
        Func<NodeAcpTurnUpdate, CancellationToken, ValueTask> onEvent,
        CancellationToken ct)
    {
        string deviceName;
        await using (var query = store.QuerySession())
        {
            var batch = query.CreateBatchQuery();
            var orgRead = batch.Load<Organization>(request.OrgId);
            var ownerRead = batch.Load<Person>(request.OwnerPersonId);
            var roomRead = batch.Load<Room>(request.Turn.Room.Value);
            var deviceRead = UserDeviceStore.FindById(batch, request.DeviceId);
            await batch.Execute(ct).ConfigureAwait(false);

            var org = await orgRead.ConfigureAwait(false);
            var owner = await ownerRead.ConfigureAwait(false);
            var room = await roomRead.ConfigureAwait(false);
            var rawDevice = await deviceRead.ConfigureAwait(false);

            if (rawDevice is not null && rawDevice.Kind == NodeDeviceKind.WorkspaceHost)
            {
                var host = UserDeviceStore.FilterWorkspaceHost(rawDevice, request.OrgId);
                if (org is null || !org.AllowWorkspaceHosts)
                {
                    return new NodeAcpTurnResult(
                        Ok: false,
                        SessionId: null,
                        FinalText: "",
                        StopReason: null,
                        ReCreatedSession: false,
                        ErrorCode: "workspace_hosts_disabled",
                        ErrorMessage: WorkspaceHostAccess.DisabledRefusal);
                }

                if (!org.AllowExternalNodeAgents)
                {
                    return new NodeAcpTurnResult(
                        Ok: false,
                        SessionId: null,
                        FinalText: "",
                        StopReason: null,
                        ReCreatedSession: false,
                        ErrorCode: "external_agents_disabled",
                        ErrorMessage: "External bridged node agents are disabled by your organization administrator.");
                }

                if (host is null)
                {
                    return new NodeAcpTurnResult(
                        Ok: false,
                        SessionId: null,
                        FinalText: "",
                        StopReason: null,
                        ReCreatedSession: false,
                        ErrorCode: "device_not_found",
                        ErrorMessage: "The workspace host was not found or has been revoked.");
                }

                if (room is not { Kind: RoomKind.Shared, Archived: false }
                    || !WorkspaceHostAccess.IsTurnAllowed(request.Turn, room, host.HostScope))
                {
                    return new NodeAcpTurnResult(
                        Ok: false,
                        SessionId: null,
                        FinalText: "",
                        StopReason: null,
                        ReCreatedSession: false,
                        ErrorCode: "unauthorized_context",
                        ErrorMessage: room is { Kind: RoomKind.Private }
                            ? WorkspaceHostAccess.PrivateRoomRefusal
                            : WorkspaceHostAccess.RoomNotAllowedRefusal);
                }

                deviceName = host.Name;
            }
            else
            {
                if (request.Turn.Speaker.Value != request.OwnerPersonId)
                {
                    return new NodeAcpTurnResult(
                        Ok: false,
                        SessionId: null,
                        FinalText: "",
                        StopReason: null,
                        ReCreatedSession: false,
                        ErrorCode: "unauthorized_context",
                        ErrorMessage: NodeAccess.PrivateRoomOnlyRefusal);
                }

                var device = UserDeviceStore.FilterOwned(
                    rawDevice,
                    request.OrgId,
                    request.OwnerPersonId);

                if (org is null || !org.AllowPersonalDevices)
                {
                    return new NodeAcpTurnResult(
                        Ok: false,
                        SessionId: null,
                        FinalText: "",
                        StopReason: null,
                        ReCreatedSession: false,
                        ErrorCode: "org_disabled",
                        ErrorMessage: NodeAccess.OrgDisabledRefusal);
                }

                if (!org.AllowExternalNodeAgents)
                {
                    return new NodeAcpTurnResult(
                        Ok: false,
                        SessionId: null,
                        FinalText: "",
                        StopReason: null,
                        ReCreatedSession: false,
                        ErrorCode: "external_agents_disabled",
                        ErrorMessage: "External bridged node agents are disabled by your organization administrator.");
                }

                if (owner is null || owner.DisabledAt is not null || owner.OrgId != request.OrgId)
                {
                    return new NodeAcpTurnResult(
                        Ok: false,
                        SessionId: null,
                        FinalText: "",
                        StopReason: null,
                        ReCreatedSession: false,
                        ErrorCode: "owner_inactive",
                        ErrorMessage: "The agent owner account is inactive.");
                }

                if (device is null || device.Kind != NodeDeviceKind.Personal || device.RevokedAt is not null)
                {
                    return new NodeAcpTurnResult(
                        Ok: false,
                        SessionId: null,
                        FinalText: "",
                        StopReason: null,
                        ReCreatedSession: false,
                        ErrorCode: "device_not_found",
                        ErrorMessage: "The paired device was not found or has been revoked.");
                }

                if (room is not { Kind: RoomKind.Private, Archived: false }
                    || !NodeAccess.IsEligibleTurn(
                        request.Turn,
                        room,
                        owner,
                        org,
                        parentSubagentRunId: null,
                        delegationDepth: 0,
                        device: device))
                {
                    return new NodeAcpTurnResult(
                        Ok: false,
                        SessionId: null,
                        FinalText: "",
                        StopReason: null,
                        ReCreatedSession: false,
                        ErrorCode: "unauthorized_context",
                        ErrorMessage: NodeAccess.PrivateRoomOnlyRefusal);
                }

                deviceName = device.Name;
            }
        }

        if (registry.IsPaused(request.DeviceId))
        {
            return new NodeAcpTurnResult(
                Ok: false,
                SessionId: null,
                FinalText: "",
                StopReason: null,
                ReCreatedSession: false,
                ErrorCode: "device_paused",
                ErrorMessage: $"Device '{deviceName}' is currently paused. Resume it to chat.");
        }

        var loopbackSpecs = request.LoopbackTools is { Count: > 0 } tools
            ? tools.Select(t => new NodeAcpLoopbackToolSpec(t.Name, t.Description, t.InputSchemaJson)).ToList()
            : null;

        var args = new AcpTurnStartArgs(
            TurnId: request.Turn.Turn.Value,
            ThreadId: request.Turn.Thread.Value,
            AgentSlug: request.AgentSlug,
            ExistingSessionId: request.ExistingSessionId,
            PromptText: request.PromptText,
            FallbackHistorySummary: request.FallbackHistorySummary,
            BoundRootAlias: request.BoundRootAlias,
            BoundMode: (WsTargetMode)request.BoundMode,
            WorktreeBranch: request.WorktreeBranch,
            WorkspaceKey: request.WorkspaceKey,
            AutoApproveAll: request.AutoApproveAll,
            LoopbackTools: loopbackSpecs);
        var argsJson = JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.AcpTurnStartArgs);
        var callKey = $"acp-{Guid.NewGuid():N}";

        var hubResult = await DispatchToHubAsync(
            request.DeviceId,
            request.OrgId,
            request.OwnerPersonId,
            request.Turn.Thread.Value,
            request.Turn.Turn.Value,
            request.Turn.Room.Value,
            deviceName,
            NodeToolNames.AcpTurn,
            callKey,
            argsJson,
            request.Turn.Agent.Value,
            timeoutSeconds: MaxAcpTurnTimeoutSeconds,
            dangerWarnings: null,
            offlineErrorCode: "device_offline",
            offlineMessage: $"Device '{deviceName}' is currently offline.",
            onStatus: null,
            waitForReconnect: true,
            ct,
            onAcpEvent: onEvent,
            onLoopbackToolCall: request.OnLoopbackToolCall).ConfigureAwait(false);

        if (!hubResult.Ok)
        {
            return new NodeAcpTurnResult(
                Ok: false,
                SessionId: null,
                FinalText: "",
                StopReason: null,
                ReCreatedSession: false,
                ErrorCode: hubResult.ErrorCode,
                ErrorMessage: hubResult.ErrorMessage);
        }

        try
        {
            var reply = JsonSerializer.Deserialize(hubResult.Content, NodeProtocolJsonContext.Default.AcpTurnReply);
            if (reply is null)
            {
                return new NodeAcpTurnResult(
                    Ok: false,
                    SessionId: null,
                    FinalText: "",
                    StopReason: null,
                    ReCreatedSession: false,
                    ErrorCode: "invalid_reply",
                    ErrorMessage: "The bridged ACP node returned an empty reply.");
            }

            return new NodeAcpTurnResult(
                Ok: true,
                SessionId: reply.SessionId,
                FinalText: reply.FinalText,
                StopReason: reply.StopReason,
                ReCreatedSession: reply.ReCreatedSession);
        }
        catch (JsonException)
        {
            return new NodeAcpTurnResult(
                Ok: false,
                SessionId: null,
                FinalText: "",
                StopReason: null,
                ReCreatedSession: false,
                ErrorCode: "invalid_reply",
                ErrorMessage: "The bridged ACP node returned an invalid reply payload.");
        }
    }

    public async Task NotifyServerDecisionAsync(Guid turnId, string callId, bool granted, string mode, CancellationToken ct)
    {
        if (!registry.TryGetActiveAcpCallForTurn(turnId, out var deviceId, out var callKey))
            return;
        if (!registry.TryGetLiveConnectionId(deviceId, out var connectionId))
            return;

        try
        {
            var normalizedMode = !granted
                ? "deny"
                : string.Equals(mode, "turn", StringComparison.OrdinalIgnoreCase)
                    ? "turn"
                    : "once";
            await hub.Clients.Client(connectionId)
                .SendAsync(
                    NodeHubMethods.DeliverAcpPermissionDecision,
                    new NodeAcpPermissionDecision(callKey, callId, granted, normalizedMode),
                    ct)
                .ConfigureAwait(false);
        }
        catch
        {
            // Best-effort push; node may have disconnected or timed out.
        }
    }

    private static string? ValidateWorkspaceHostCallerContext(
        NodeWorkspaceCallRequest request,
        Guid sharedRoomId,
        Room? room,
        UserDevice host)
    {
        if (room is not { Archived: false, Gone: false, DeletingAt: null } || room.OrgId != request.OrgId)
            return "The target room was not found in this organization.";

        if (room.Kind == RoomKind.Private)
            return WorkspaceHostAccess.PrivateRoomRefusal;

        if (request.Turn is { } turn)
        {
            if (request.ViewerPersonId is not null || request.IsBackgroundProcessPoll || request.IsLifecycleCleanup)
                return "Workspace host access is not permitted with mixed execution contexts.";

            if (turn.Room.Value != sharedRoomId)
                return "Workspace host turn room must match the bound room workspace.";

            if (!WorkspaceHostAccess.IsTurnAllowed(
                    turn,
                    room,
                    host.HostScope,
                    parentSubagentRunId: request.ParentSubagentRunId,
                    delegationDepth: request.DelegationDepth))
            {
                return WorkspaceHostAccess.RoomNotAllowedRefusal;
            }

            if (request.Tool is NodeWorkspaceToolNames.ProcessStopWorkspace or NodeWorkspaceToolNames.WorktreeRemove or NodeWorkspaceToolNames.CloneRemove)
                return "Workspace lifecycle cleanup tools cannot run directly inside an agent turn.";

            return null;
        }

        if (request.ViewerPersonId is { } viewerId)
        {
            if (request.IsBackgroundProcessPoll || request.IsLifecycleCleanup)
                return "Workspace host access is not permitted with mixed execution contexts.";

            if (!room.People.Contains(viewerId))
                return "Only members of the room can read files from its workspace.";

            if (!WorkspaceHostAccess.IsRoomAllowed(sharedRoomId, host.HostScope))
                return WorkspaceHostAccess.RoomNotAllowedRefusal;

            if (request.Tool is not (NodeWorkspaceToolNames.List
                or NodeWorkspaceToolNames.ReadFile
                or NodeWorkspaceToolNames.ExportFile
                or NodeWorkspaceToolNames.Usage))
            {
                return "Viewer access to a workspace host is strictly read-only.";
            }

            return null;
        }

        if (request.IsBackgroundProcessPoll)
        {
            if (request.IsLifecycleCleanup)
                return "Workspace host access is not permitted with mixed execution contexts.";

            if (!WorkspaceHostAccess.IsRoomAllowed(sharedRoomId, host.HostScope))
                return WorkspaceHostAccess.RoomNotAllowedRefusal;

            return request.Tool == NodeWorkspaceToolNames.ProcessGet
                ? null
                : "Background process polling is restricted to ws_process_get.";
        }

        return "Workspace host access is not permitted in this execution context.";
    }

    private static string? ValidateWorkspaceCallerContext(
        NodeWorkspaceCallRequest request,
        Room? room,
        Person owner,
        Organization org,
        UserDevice device)
    {
        if (request.Turn is { } turn)
        {
            if (request.ViewerPersonId is not null || request.IsBackgroundProcessPoll || request.IsLifecycleCleanup)
                return "Personal device workspace access is not permitted with mixed execution contexts.";

            if (room is not { Kind: RoomKind.Private, Archived: false })
                return NodeAccess.PrivateRoomOnlyRefusal;

            if (!NodeAccess.IsEligibleTurn(turn, room, owner, org, request.ParentSubagentRunId, request.DelegationDepth, device))
                return NodeAccess.PrivateRoomOnlyRefusal;

            if (request.Tool is NodeWorkspaceToolNames.ProcessStopWorkspace or NodeWorkspaceToolNames.WorktreeRemove or NodeWorkspaceToolNames.CloneRemove)
                return "Workspace lifecycle cleanup tools cannot run directly inside an agent turn.";

            return null;
        }

        if (request.ViewerPersonId is { } viewerId)
        {
            if (request.IsBackgroundProcessPoll || request.IsLifecycleCleanup)
                return "Personal device workspace access is not permitted with mixed execution contexts.";

            if (viewerId != request.OwnerPersonId)
                return "Only the workspace owner can read files from a personal device workspace.";

            if (request.Tool is not (NodeWorkspaceToolNames.List
                or NodeWorkspaceToolNames.ReadFile
                or NodeWorkspaceToolNames.ExportFile
                or NodeWorkspaceToolNames.Usage))
            {
                return "Viewer access to a personal device workspace is strictly read-only.";
            }

            return null;
        }

        if (request.IsBackgroundProcessPoll)
        {
            if (request.IsLifecycleCleanup)
                return "Personal device workspace access is not permitted with mixed execution contexts.";

            return request.Tool == NodeWorkspaceToolNames.ProcessGet
                ? null
                : "Background process polling is restricted to ws_process_get.";
        }

        if (request.IsLifecycleCleanup)
        {
            return request.Tool is NodeWorkspaceToolNames.ProcessStopWorkspace or NodeWorkspaceToolNames.WorktreeRemove or NodeWorkspaceToolNames.CloneRemove
                ? null
                : "Lifecycle cleanup is restricted to ws_process_stop_workspace and ws_worktree_remove.";
        }

        return "Personal device workspace access is not permitted in this execution context.";
    }

    private static int ResolveWorkspaceTimeoutSeconds(string tool, string argumentsJson)
    {
        if (!string.Equals(tool, NodeWorkspaceToolNames.Run, StringComparison.Ordinal))
            return 60;

        try
        {
            var args = JsonSerializer.Deserialize(argumentsJson, NodeProtocolJsonContext.Default.WsRunArgs);
            if (args is { TimeoutSeconds: > 0 })
                return Math.Clamp(args.TimeoutSeconds, 1, 600);
        }
        catch (JsonException)
        {
            // Fall back to default; the node validates ArgumentsJson authoritatively.
        }

        return 120;
    }

    private Task<NodeBridgeCallResult> DispatchToHubAsync(
        Guid deviceId,
        TurnContext turn,
        string deviceName,
        string tool,
        string callKey,
        string argumentsJson,
        string? agentName,
        int timeoutSeconds,
        IReadOnlyList<string>? dangerWarnings,
        string offlineErrorCode,
        string offlineMessage,
        Func<NodeBridgeStatusUpdate, Task>? onStatus,
        CancellationToken ct) =>
        DispatchToHubAsync(
            deviceId,
            turn.Org.Value,
            turn.Speaker.Value,
            turn.Thread.Value,
            turn.Turn.Value,
            turn.Room.Value,
            deviceName,
            tool,
            callKey,
            argumentsJson,
            agentName,
            timeoutSeconds,
            dangerWarnings,
            offlineErrorCode,
            offlineMessage,
            onStatus,
            waitForReconnect: true,
            ct);

    private async Task<NodeBridgeCallResult> DispatchToHubAsync(
        Guid deviceId,
        Guid orgId,
        Guid personId,
        Guid threadId,
        Guid turnId,
        Guid roomId,
        string deviceName,
        string tool,
        string callKey,
        string argumentsJson,
        string? agentName,
        int timeoutSeconds,
        IReadOnlyList<string>? dangerWarnings,
        string offlineErrorCode,
        string offlineMessage,
        Func<NodeBridgeStatusUpdate, Task>? onStatus,
        bool waitForReconnect,
        CancellationToken ct,
        Func<NodeAcpTurnUpdate, CancellationToken, ValueTask>? onAcpEvent = null,
        Func<NodeAcpLoopbackToolCall, CancellationToken, Task<NodeAcpLoopbackToolOutcome>>? onLoopbackToolCall = null)
    {
        if (!registry.TryGetLiveConnectionId(deviceId, out var connectionId))
        {
            if (!waitForReconnect)
                return new NodeBridgeCallResult(false, "", offlineErrorCode, offlineMessage);

            var reconnected = await registry.WaitForLiveConnectionAsync(deviceId, ReconnectWaitOnInvoke, ct).ConfigureAwait(false);
            if (reconnected is null)
                return new NodeBridgeCallResult(false, "", offlineErrorCode, offlineMessage);
            connectionId = reconnected;
        }

        var pending = registry.RegisterPendingCall(
            deviceId,
            orgId,
            personId,
            threadId,
            turnId,
            roomId,
            deviceName,
            tool,
            callKey,
            onStatus,
            onAcpEvent,
            onLoopbackToolCall);

        try
        {
            var wireReq = new NodeToolRequest(
                callKey,
                tool,
                argumentsJson,
                agentName,
                timeoutSeconds,
                dangerWarnings);

            await hub.Clients.Client(connectionId)
                .SendAsync(NodeHubMethods.ExecuteTool, wireReq, ct)
                .ConfigureAwait(false);

            using var reg = ct.Register(() =>
            {
                pending.Tcs.TrySetCanceled(ct);
                _ = CancelAsync(deviceId, callKey, "Cancelled", CancellationToken.None);
            });

            return await pending.Tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            registry.RemovePendingCall(callKey);
        }
    }
}
