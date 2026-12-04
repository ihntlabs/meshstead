using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Vault;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Vault;

public sealed record VaultListScene(IReadOnlyList<VaultRequestView> Items);

public static class ListVaultRequestsEndpoint
{
    public static async Task<(ProblemDetails, VaultListScene?)> LoadAsync(
        Guid threadId,
        [NotBody] Person caller,
        IQuerySession session,
        VaultRequestStore vaultStore,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, thread, room) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (thread is null || room is null)
            return (problem, null);

        var org = await snapshots.GetAsync(new OrgId(thread.OrgId), ct);
        var names = await AuthorNames.LoadAsync(session, thread.OrgId, ct);
        var requests = await vaultStore.ListForThreadAsync(session, threadId, ct);

        var viewer = new PersonId(caller.Id);
        var roomId = new RoomId(room.Id);
        var items = new List<VaultRequestView>();
        foreach (var req in requests)
        {
            if (!ApprovalAuthority.CanSeeVaultRequest(viewer, req, roomId, org))
                continue;
            var (canSubmit, canCancel) = ApprovalAuthority.ForVaultRequest(viewer, req, roomId, org);
            items.Add(VaultRequestView.Of(req, names.Person(req.TargetPersonId), canSubmit, canCancel));
        }

        return (WolverineContinue.NoProblems, new VaultListScene(items));
    }

    [WolverineGet("/api/threads/{threadId}/vault-requests")]
    public static IReadOnlyList<VaultRequestView> Get(
        [NotBody] Person caller,
        [NotBody] VaultListScene scene) => scene.Items;
}
