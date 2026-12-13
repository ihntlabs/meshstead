using Marten;
using Meshstead.MailCalendar;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.MailCalendar;

public sealed record MailCalConfigListScene(IReadOnlyList<MailCalConfigRequestView> Items);

public static class ListMailCalConfigRequestsEndpoint
{
    public static async Task<(ProblemDetails, MailCalConfigListScene?)> LoadAsync(
        Guid threadId,
        [NotBody] Person caller,
        IQuerySession session,
        MailCalConfigRequestStore configStore,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, thread, room) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (thread is null || room is null)
            return (problem, null);

        if (room.Kind != RoomKind.Private)
            return (WolverineContinue.NoProblems, new MailCalConfigListScene([]));

        var org = await snapshots.GetAsync(new OrgId(thread.OrgId), ct);
        var requests = await configStore.ListForThreadAsync(session, threadId, ct);

        var viewer = new PersonId(caller.Id);
        var roomId = new RoomId(room.Id);
        var items = new List<MailCalConfigRequestView>();
        foreach (var req in requests)
        {
            if (!ApprovalAuthority.CanSeeMailCalConfigRequest(viewer, req, roomId, org))
                continue;
            var (canSubmit, canCancel) = ApprovalAuthority.ForMailCalConfigRequest(viewer, req, roomId, org);
            items.Add(MailCalConfigRequestView.Of(req, canSubmit, canCancel));
        }

        return (WolverineContinue.NoProblems, new MailCalConfigListScene(items));
    }

    [WolverineGet("/api/threads/{threadId}/mail-cal-config-requests")]
    public static IReadOnlyList<MailCalConfigRequestView> Get(
        [NotBody] Person caller,
        [NotBody] MailCalConfigListScene scene) => scene.Items;
}
