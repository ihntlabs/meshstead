using Marten;
using Meshstead.Devices;
using Meshstead.NodeProtocol;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.SignalR;

namespace Meshstead.Web.Devices;

/// <summary>
/// Server-side <see cref="INodeBridge"/> implementation over <see cref="NodeHub"/> and <see cref="NodeConnectionRegistry"/>.
/// Re-verifies the canonical Wall-1 <see cref="NodeAccess.IsEligibleTurn"/> gate, org kill-switch, and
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
        }

        if (!registry.TryGetLiveConnectionId(request.DeviceId, out var connectionId))
        {
            var reconnected = await registry.WaitForLiveConnectionAsync(request.DeviceId, ReconnectWaitOnInvoke, ct).ConfigureAwait(false);
            if (reconnected is null)
            {
                return new NodeBridgeCallResult(false, "", "DeviceOffline", "The paired device is currently offline.");
            }
            connectionId = reconnected;
        }

        var pending = registry.RegisterPendingCall(request.DeviceId, request.CallKey, onStatus);
        try
        {
            var wireReq = new NodeToolRequest(
                request.CallKey,
                request.Tool,
                request.ArgumentsJson,
                request.AgentName,
                request.TimeoutSeconds);

            await hub.Clients.Client(connectionId)
                .SendAsync(NodeHubMethods.ExecuteTool, wireReq, ct)
                .ConfigureAwait(false);

            using var reg = ct.Register(() =>
            {
                pending.Tcs.TrySetCanceled(ct);
                _ = CancelAsync(request.DeviceId, request.CallKey, "Cancelled", CancellationToken.None);
            });

            return await pending.Tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            registry.RemovePendingCall(request.CallKey);
        }
    }

    public async Task CancelAsync(Guid deviceId, string callKey, string reason, CancellationToken ct)
    {
        if (!registry.TryGetLiveConnectionId(deviceId, out var connectionId))
            return;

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
}
