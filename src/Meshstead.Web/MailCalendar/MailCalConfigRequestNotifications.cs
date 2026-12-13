using Marten;
using Meshstead.MailCalendar;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.SignalR;

namespace Meshstead.Web.MailCalendar;

/// <summary>
/// Broadcasts newly created and updated inline personal mail/calendar configuration cards strictly to
/// <see cref="MailCalConfigRequest.TargetPersonId"/> in their private 1:1 thread, never sending any secret material.
/// </summary>
public static class MailCalConfigRequestNoticeHandler
{
    public static Task Handle(
        MailCalConfigRequestCreated m,
        MailCalConfigRequestStore configStore,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        ConnectionRegistry registry,
        IHubContext<ChatHub> hub,
        CancellationToken ct) =>
        BroadcastAsync(m.RequestId, "mailCalConfigRequestCreated", configStore, session, snapshots, registry, hub, ct);

    public static Task Handle(
        MailCalConfigRequestUpdated m,
        MailCalConfigRequestStore configStore,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        ConnectionRegistry registry,
        IHubContext<ChatHub> hub,
        CancellationToken ct) =>
        BroadcastAsync(m.RequestId, "mailCalConfigRequestUpdated", configStore, session, snapshots, registry, hub, ct);

    private static async Task BroadcastAsync(
        Guid requestId,
        string method,
        MailCalConfigRequestStore configStore,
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
            if (person.Value != req.TargetPersonId)
                continue;
            if (!ApprovalAuthority.CanSeeMailCalConfigRequest(person, req, roomId, org))
                continue;
            var (canSubmit, canCancel) = ApprovalAuthority.ForMailCalConfigRequest(person, req, roomId, org);
            var view = MailCalConfigRequestView.Of(req, canSubmit, canCancel);
            await hub.Clients.Client(connection).SendAsync(method, view, ct);
        }
    }
}
