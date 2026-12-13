using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools.Admin;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.SignalR;

namespace Meshstead.Web.Admin;

/// <summary>
/// Broadcasts newly created and updated inline admin configuration cards to the target active admin
/// viewing their private 1:1 thread, never sending any secret material.
/// </summary>
public static class AdminConfigRequestNoticeHandler
{
    public static Task Handle(
        AdminConfigRequestCreated m,
        AdminConfigRequestStore configStore,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        ConnectionRegistry registry,
        IHubContext<ChatHub> hub,
        CancellationToken ct) =>
        BroadcastAsync(m.RequestId, "adminConfigRequested", configStore, session, snapshots, registry, hub, ct);

    public static Task Handle(
        AdminConfigRequestUpdated m,
        AdminConfigRequestStore configStore,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        ConnectionRegistry registry,
        IHubContext<ChatHub> hub,
        CancellationToken ct) =>
        BroadcastAsync(m.RequestId, "adminConfigRequestUpdated", configStore, session, snapshots, registry, hub, ct);

    private static async Task BroadcastAsync(
        Guid requestId,
        string method,
        AdminConfigRequestStore configStore,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        ConnectionRegistry registry,
        IHubContext<ChatHub> hub,
        CancellationToken ct)
    {
        var req = await configStore.FindByIdAsync(session, requestId, ct);
        if (req is null) return;

        var joined = registry.InThread(req.ThreadId);
        if (joined.Count == 0) return;

        var org = await snapshots.GetAsync(new OrgId(req.OrgId), ct);
        var roomId = new RoomId(req.RoomId);

        foreach (var (connection, person) in joined)
        {
            if (!ApprovalAuthority.CanSeeConfigRequest(person, req, roomId, org))
                continue;
            var (canSubmit, canCancel) = ApprovalAuthority.ForConfigRequest(person, req, roomId, org);
            var view = AdminConfigRequestView.Of(req, canSubmit, canCancel);
            await hub.Clients.Client(connection).SendAsync(method, view, ct);
        }
    }
}
