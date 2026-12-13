using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools.Admin;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record AdminConfigListScene(IReadOnlyList<AdminConfigRequestView> Items);

public static class ListAdminConfigRequestsEndpoint
{
    public static async Task<(ProblemDetails, AdminConfigListScene?)> LoadAsync(
        Guid threadId,
        [NotBody] Person caller,
        IQuerySession session,
        AdminConfigRequestStore configStore,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, thread, room) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (thread is null || room is null)
            return (problem, null);

        if (room.Kind != RoomKind.Private)
            return (WolverineContinue.NoProblems, new AdminConfigListScene([]));

        var org = await snapshots.GetAsync(new OrgId(thread.OrgId), ct);
        var requests = await configStore.ListForThreadAsync(session, threadId, ct);

        var viewer = new PersonId(caller.Id);
        var roomId = new RoomId(room.Id);
        var items = new List<AdminConfigRequestView>();
        foreach (var req in requests)
        {
            if (!ApprovalAuthority.CanSeeConfigRequest(viewer, req, roomId, org))
                continue;
            var (canSubmit, canCancel) = ApprovalAuthority.ForConfigRequest(viewer, req, roomId, org);
            items.Add(AdminConfigRequestView.Of(req, canSubmit, canCancel));
        }

        return (WolverineContinue.NoProblems, new AdminConfigListScene(items));
    }

    [WolverineGet("/api/threads/{threadId}/config-requests")]
    public static IReadOnlyList<AdminConfigRequestView> Get(
        [NotBody] Person caller,
        [NotBody] AdminConfigListScene scene) => scene.Items;
}
