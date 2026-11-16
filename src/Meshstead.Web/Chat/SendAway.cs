using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class SendAwayEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue with
    /// the chat's own room for someone in it, otherwise a 404 problem with the fixed RFC body. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>). The chat it hands on is not taken: the send-away reads it again under the chat's lock.
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// Anyone in a shared room may send one of its agents away, listening or not: one whose listening lapsed may still be working.
    /// It stops that agent's listening turns (<see cref="ConversationThread.SentAway"/>) and withdraws their cards: each of the
    /// agent's waiting cards is sent an <see cref="ExpireApproval"/> ("sent-away"), and its handler decides under the lock. A named
    /// turn's card is left, and the named turn goes on. A 204 that records and sends nothing in a private room (it never listens),
    /// for an agent already sent away and not named since, or for one not in the room. Posts nothing into the thread. It takes the
    /// session because it locks the chat's stream (the gate has already decided): what it reads is read under that lock, so two
    /// send-aways, or a send-away and a card being asked, cannot both act on the same state.
    /// </summary>
    // Idiom deviation: the verdict is decided inside the write, under the chat's lock: a chat closed (deleted) between the gate and the
    // lock answers 404, which is only known once the lock is held. Under default 2 of plan 2026-11-16-idiom-cleanup-2 that 404 stays in
    // this method rather than in a Validate/Load ProblemDetails (a later before-method that took the exclusive lock could return one;
    // today the lock is taken here, after the gate). As (int, OutgoingMessages) that 404 would be empty while the gate's 404 for the
    // same closed chat carries the fixed RFC body; from this method a ProblemDetails would answer 200 and cascade (skill
    // wolverine-http-return-types, "Traps"). So keep IResult, with the shared refusal bytes (Refusals.NotFound through
    // TypedResults.Problem, byte-identical to the gate's).
    [WolverinePost("/api/threads/{threadId}/agents/{agentId}/send-away")]
    public static async Task<(IResult, OutgoingMessages)> Post(Guid threadId, string agentId, [NotBody] Room room, [NotBody] Person caller,
        IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        // Locked here, after the gate, not by [WriteAggregate(LoadStyle = Exclusive)]: that loads the stream before Load has decided, so a caller who may not send it away would take the chat's lock.
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        // Closed (deleted) between the gate and the lock: it takes no write, and answers as a thread that is gone.
        if (stream.Aggregate is not { Closed: false } thread) return (TypedResults.Problem(Refusals.NotFound()), []);
        if (room.Kind == RoomKind.Private || thread.Dismissed.Contains(agentId) || !room.Agents.Contains(agentId))
            return (TypedResults.NoContent(), []);

        stream.AppendOne(new AgentDisengaged(agentId, DisengageReason.Dismissed, caller.Id, clock.GetUtcNow()));
        // Sent only once this commits, through the outbox.
        var cascade = new OutgoingMessages { new EngagementChanged(threadId) };
        foreach (var pending in thread.PendingApprovals.Values.Where(p => p.Agent == agentId))
            cascade.Add(new ExpireApproval(threadId, pending.TurnId, pending.CallId, Approvals.SentAwayReason));
        return (TypedResults.NoContent(), cascade);
    }
}
