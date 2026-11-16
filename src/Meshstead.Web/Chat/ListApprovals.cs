using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ListApprovalsEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue with
    /// the chat and its own room for someone in the chat's room, otherwise a 404 problem with the fixed RFC body. The caller is the
    /// caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// The thread's pending approvals that the caller may see, oldest first, each with what the caller may do with it.
    /// A card the caller may not see is left out, as if it did not exist; a 404 problem (from <see cref="LoadAsync"/>) unless the
    /// caller is in the thread's room.
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/approvals")]
    public static async Task<IReadOnlyList<ApprovalView>> Get([NotBody] ConversationThread thread, [NotBody] Room room, [NotBody] Person caller,
        IQuerySession session, IOrgSnapshotSource snapshots, CancellationToken ct)
    {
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
