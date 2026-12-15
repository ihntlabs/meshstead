using Marten;
using Meshstead.Channels;
using Meshstead.Devices;
using Meshstead.NodeProtocol;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.SignalR;

namespace Meshstead.Web.Devices;

/// <summary>
/// Server-side <see cref="INodeBridge"/> implementation over <see cref="NodeHub"/> and <see cref="NodeConnectionRegistry"/>.
/// Re-verifies the canonical Wall-1 <see cref="NodeAccess.IsEligibleTurn"/> gate, org kill-switch, pause state, and
/// device ownership/revocation immediately before dispatching any call over the WebSocket.
/// </summary>
public sealed class NodeBridge(
    NodeConnectionRegistry registry,
    IHubContext<NodeHub> hub,
    IDocumentStore store) : INodeBridge
{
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

    private async Task<NodeBridgeCallResult> DispatchToHubAsync(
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
        CancellationToken ct)
    {
        if (!registry.TryGetLiveConnectionId(deviceId, out var connectionId))
        {
            var reconnected = await registry.WaitForLiveConnectionAsync(deviceId, ReconnectWaitOnInvoke, ct).ConfigureAwait(false);
            if (reconnected is null)
                return new NodeBridgeCallResult(false, "", offlineErrorCode, offlineMessage);
            connectionId = reconnected;
        }

        var pending = registry.RegisterPendingCall(
            deviceId,
            turn.Org.Value,
            turn.Speaker.Value,
            turn.Thread.Value,
            turn.Turn.Value,
            turn.Room.Value,
            deviceName,
            tool,
            callKey,
            onStatus);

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
