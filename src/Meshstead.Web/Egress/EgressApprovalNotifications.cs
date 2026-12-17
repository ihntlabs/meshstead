using Marten;
using Meshstead.Egress;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.SignalR;

namespace Meshstead.Web.Egress;

/// <summary>
/// Broadcasts newly created and updated inline egress approval cards to room members connected to the thread.
/// Only org admins receive <c>canDecide: true</c>.
/// </summary>
public static class EgressApprovalNoticeHandler
{
    public static Task Handle(
        EgressApprovalRequestCreated m,
        EgressApprovalRequestStore approvalStore,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        ConnectionRegistry registry,
        IHubContext<ChatHub> hub,
        CancellationToken ct) =>
        BroadcastAsync(m.RequestId, "egressApprovalRequestCreated", approvalStore, session, snapshots, registry, hub, ct);

    public static Task Handle(
        EgressApprovalRequestUpdated m,
        EgressApprovalRequestStore approvalStore,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        ConnectionRegistry registry,
        IHubContext<ChatHub> hub,
        CancellationToken ct) =>
        BroadcastAsync(m.RequestId, "egressApprovalRequestUpdated", approvalStore, session, snapshots, registry, hub, ct);

    private static async Task BroadcastAsync(
        Guid requestId,
        string method,
        EgressApprovalRequestStore approvalStore,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        ConnectionRegistry registry,
        IHubContext<ChatHub> hub,
        CancellationToken ct)
    {
        var req = await approvalStore.FindByIdAsync(session, requestId, ct);
        if (req is null) return;

        var joined = registry.InThread(req.ThreadId);
        if (joined.Count == 0) return;

        var room = await session.LoadAsync<Room>(req.RoomId, ct);
        if (room is null || room.Gone || room.OrgId != req.OrgId) return;

        var org = await snapshots.GetAsync(new OrgId(req.OrgId), ct);

        foreach (var (connection, person) in joined)
        {
            if (!room.People.Contains(person.Value))
                continue;
            var canDecide = org.People.TryGetValue(person, out var role) && role == OrgRole.Admin;
            var view = EgressApprovalRequestView.Of(req, canDecide);
            await hub.Clients.Client(connection).SendAsync(method, view, ct);
        }
    }
}
