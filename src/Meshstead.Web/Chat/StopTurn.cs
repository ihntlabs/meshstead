using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class StopTurnEndpoint
{
    /// <summary>The member gate, as Send away's: a continue for someone in the chat's room, otherwise a 404 with the fixed body.</summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// Anyone in the chat may stop the turn running in it, named or listening (<see cref="ConversationThread.StopReason"/>): it makes no
    /// further model call, its calls not yet sent are refused, and it passes "stopped". Each card it waits on is sent an
    /// <see cref="ExpireApproval"/> ("stopped"), decided by its handler under the lock. A call already running finishes first. A 204 that
    /// writes nothing for a turn that is not this chat's, has not started or has ended, or is already stopped. Locked here, after the
    /// gate, as Send away is, for the same reason (see <see cref="SendAwayEndpoint"/>).
    /// </summary>
    [WolverinePost("/api/threads/{threadId}/turns/{turnId}/stop")]
    public static async Task<(IResult, OutgoingMessages)> Post(Guid threadId, Guid turnId, [NotBody] Room room, [NotBody] Person caller,
        IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        if (stream.Aggregate is not { Closed: false } thread) return (TypedResults.Problem(Refusals.NotFound()), []);
        var turn = await session.LoadAsync<TurnRecord>(turnId, ct);
        if (turn is not { Status: TurnStatus.Started or TurnStatus.AwaitingApproval } || turn.ThreadId != threadId || thread.StoppedTurns.Contains(turnId))
            return (TypedResults.NoContent(), []);

        stream.AppendOne(new TurnStopRequested(turnId, caller.Id, clock.GetUtcNow()));
        // Sent only once this commits, through the outbox.
        var cascade = new OutgoingMessages();
        foreach (var pending in thread.PendingApprovals.Values.Where(p => p.TurnId == turnId))
            cascade.Add(new ExpireApproval(threadId, turnId, pending.CallId, Approvals.StoppedReason));
        return (TypedResults.NoContent(), cascade);
    }
}
