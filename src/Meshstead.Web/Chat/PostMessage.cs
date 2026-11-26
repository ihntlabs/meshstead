using Marten;
using Meshstead.Addressing;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record PostMessage(string? Text);
public sealed record MessageAccepted(Guid MessageId);

public static class PostMessageEndpoint
{
    public const string TextTitle = "A message is 1 to 64,000 characters.";

    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue with
    /// the chat's own room for someone in it, otherwise a 404 problem with the fixed RFC body. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>). The chat it hands on is not taken: the post reads it again under the chat's lock.
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// After the gate, in this order: 409 for an archived room (restore it first); 400 for text that is empty or over
    /// <see cref="Messages.MaxLength"/>. (A post that passed this just before the archive is harmless: no turn it queues will start.)
    /// </summary>
    public static ProblemDetails Validate(PostMessage cmd, [NotBody] Room room)
    {
        if (room.Archived) return Refusals.Conflict(RoomAccess.ArchivedTitle);
        if (string.IsNullOrEmpty(cmd.Text) || cmd.Text.Length > Messages.MaxLength) return Refusals.BadRequest(TextTitle);
        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Posts as the authenticated caller. There is no way to name another author. Who answers is
    /// decided here (<see cref="Meshstead.Addressing.Addressing"/>): each planned turn is recorded and cascaded as a
    /// <see cref="RunTurn"/> through the outbox; optional ones wait out the debounce. It takes the session because it locks the
    /// chat's stream (the gate has already decided), and answers a 404 problem if the chat was closed (deleted) while it waited for
    /// the lock. 202 with <see cref="MessageAccepted"/> and the chat's messages as its <c>Location</c>.
    /// </summary>
    // Idiom deviation: the verdict is decided inside the write, under the chat's lock: whether the chat is still open is only known
    // once the lock is held and the stream read. Under default 2 of plan 2026-11-16-idiom-cleanup-2 that 404 stays in this method
    // rather than in a Validate/Load ProblemDetails (a later before-method that took the exclusive lock could return one; today the lock
    // is taken here, after the gate). From this method a ProblemDetails would answer 200 and send the cascade (skill
    // wolverine-http-return-types "Traps"), and the status is not a constant, so not an AcceptResponse: keep IResult, with the shared
    // refusal bytes (Refusals.NotFound through TypedResults.Problem, byte-identical to the gate's 404). The 202 is the concrete
    // TypedResults.Accepted it always was.
    [WolverinePost("/api/threads/{threadId}/messages")]
    public static async Task<(IResult, OutgoingMessages)> Post(Guid threadId, PostMessage cmd, [NotBody] Room room, [NotBody] Person caller,
        IDocumentSession session, TimeProvider clock, EngagementSettings engagement, CancellationToken ct)
    {
        // Several writers share a thread stream (people posting, the turn runner); the exclusive
        // fetch locks it, so appends serialize and the engagement read here is the current one. Locked here, after the gate, not by
        // [WriteAggregate(LoadStyle = Exclusive)]: that loads the stream before Load has decided, so a caller who may not post would take the chat's lock.
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        // The thread may have been closed (deleted) between the gate and the lock: it takes no post then.
        if (stream.Aggregate is not { Closed: false } thread) return (TypedResults.Problem(Refusals.NotFound()), []);
        var now = clock.GetUtcNow();
        var text = cmd.Text!; // Validate refused a null
        var posted = new MessagePosted(
            Guid.NewGuid(), threadId, room.Id, room.OrgId,
            AuthorKind.Person, caller.Id.ToString(), text,
            Scope.Room(new RoomId(room.Id)).ToString(), [], [],
            now, null, OffRecord: thread.OffRecord);
        stream.AppendOne(posted);

        var names = await AuthorNames.LoadAsync(session, room.OrgId, ct);
        var agents = room.Agents.Select(a => new RoomAgent(a, names.Agent(a))).ToList();
        var otherPeople = room.People.Where(p => p != caller.Id).Select(names.Person).ToList();
        var decision = Meshstead.Addressing.Addressing.Decide(text, room.Kind, agents, otherPeople, thread.Engaged, now, engagement, dismissed: thread.Dismissed);

        var cascade = new OutgoingMessages { new BroadcastMessage(posted.MessageId, threadId) };
        foreach (var ending in decision.Ended)
            stream.AppendOne(new AgentDisengaged(ending.Agent, ending.Reason, null, ending.At));
        foreach (var agent in decision.Engage)
            stream.AppendOne(new AgentEngaged(agent, caller.Id, posted.MessageId, now));
        foreach (var turn in decision.Turns)
        {
            stream.AppendOne(new TurnQueued(TurnIds.ForTrigger(posted.MessageId, turn.Agent).Value, turn.Agent, posted.MessageId, turn.Mode));
            var run = new RunTurn(threadId, posted.MessageId, turn.Agent, turn.Mode, turn.NamedPlainly);
            if (turn.Mode == TurnMode.Optional && engagement.Debounce > TimeSpan.Zero) cascade.Add(run.DelayedFor(engagement.Debounce));
            else cascade.Add(run);
        }
        if (decision.Ended.Count > 0 || decision.Engage.Count > 0) cascade.Add(new EngagementChanged(threadId));
        return (TypedResults.Accepted($"/api/threads/{threadId}/messages", new MessageAccepted(posted.MessageId)), cascade);
    }
}
