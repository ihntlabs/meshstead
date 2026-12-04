using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Vault;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.SignalR;

namespace Meshstead.Web.Vault;

/// <summary>
/// Broadcasts newly created and updated inline vault requests to connected thread viewers,
/// computing <see cref="VaultRequestView.CanSubmit"/> and <see cref="VaultRequestView.CanCancel"/>
/// per connection via <see cref="ApprovalAuthority"/>.
/// </summary>
public static class VaultRequestNoticeHandler
{
    public static Task Handle(
        VaultRequestCreated m,
        VaultRequestStore vaultStore,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        ConnectionRegistry registry,
        IHubContext<ChatHub> hub,
        CancellationToken ct) =>
        BroadcastAsync(m.RequestId, "vaultRequested", vaultStore, session, snapshots, registry, hub, ct);

    public static Task Handle(
        VaultRequestUpdated m,
        VaultRequestStore vaultStore,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        ConnectionRegistry registry,
        IHubContext<ChatHub> hub,
        CancellationToken ct) =>
        BroadcastAsync(m.RequestId, "vaultRequestUpdated", vaultStore, session, snapshots, registry, hub, ct);

    private static async Task BroadcastAsync(
        Guid requestId,
        string method,
        VaultRequestStore vaultStore,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        ConnectionRegistry registry,
        IHubContext<ChatHub> hub,
        CancellationToken ct)
    {
        var req = await vaultStore.FindByIdAsync(session, requestId, ct);
        if (req is null) return;

        var joined = registry.InThread(req.ThreadId);
        if (joined.Count == 0) return;

        var org = await snapshots.GetAsync(new OrgId(req.OrgId), ct);
        var targetName = (await session.LoadAsync<Person>(req.TargetPersonId, ct))?.DisplayName ?? "Someone";
        var roomId = new RoomId(req.RoomId);

        foreach (var (connection, person) in joined)
        {
            if (!ApprovalAuthority.CanSeeVaultRequest(person, req, roomId, org))
                continue;
            var (canSubmit, canCancel) = ApprovalAuthority.ForVaultRequest(person, req, roomId, org);
            var view = VaultRequestView.Of(req, targetName, canSubmit, canCancel);
            await hub.Clients.Client(connection).SendAsync(method, view, ct);
        }
    }
}
