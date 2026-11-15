using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ListApprovalsEndpoint
{
    /// <summary>
    /// The thread's pending approvals that the caller may see, oldest first, each with what the caller may do with it.
    /// A card the caller may not see is left out, as if it did not exist; 404 unless the caller is in the thread's room.
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/approvals")]
    public static async Task<IReadOnlyList<ApprovalView>?> Get(Guid threadId, ClaimsPrincipal user, IQuerySession session,
        IOrgSnapshotSource snapshots, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberThreadAsync(threadId, caller, ct) is not var (thread, room)) return null;

        var org = await snapshots.GetAsync(new OrgId(thread.OrgId), ct);
        var names = (await session.Query<Person>().Where(p => p.OrgId == thread.OrgId).ToListAsync(ct))
            .ToDictionary(p => p.Id, p => p.DisplayName);
        // Each card's turn, for its mode: a listening turn's card offers Send away (read here, not stored on the card).
        var turns = await session.LoadManyAsync<TurnRecord>(ct, thread.PendingApprovals.Values.Select(a => a.TurnId).Distinct().ToList());
        var me = new PersonId(caller.Id);
        return thread.PendingApprovals.Values
            .OrderBy(a => a.RequestedAt)
            .Select(a => ApprovalView.For(me, a, new RoomId(room.Id), org, names.GetValueOrDefault(a.Owner, "Someone"),
                turns.Any(t => t.Id == a.TurnId && t.Mode == TurnMode.Optional)))
            .OfType<ApprovalView>()
            .ToList();
    }
}
