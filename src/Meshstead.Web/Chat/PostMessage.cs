using System.Security.Claims;
using Marten;
using Meshstead.Addressing;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record PostMessage(string? Text);
public sealed record MessageAccepted(Guid MessageId);

public static class PostMessageEndpoint
{
    public const string TextTitle = "A message is 1 to 64,000 characters.";

    /// <summary>The member gate (<see cref="RoomAccess.MemberOfThreadAsync"/>): a continue for someone in the chat's room, otherwise an empty 404.</summary>
    public static Task<(IResult, Room?, Person)> LoadAsync(Guid threadId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, user, ct);

    /// <summary>
    /// After the gate, in this order: 409 for an archived room (restore it first); 400 for text that is empty or over
    /// <see cref="Messages.MaxLength"/>. (A post that passed this just before the archive is harmless: no turn it queues will start.)
    /// </summary>
    public static IResult Validate(PostMessage cmd, [NotBody] Room room)
    {
        if (room.Archived) return RoomAccess.ArchivedRefusal();
        if (string.IsNullOrEmpty(cmd.Text) || cmd.Text.Length > Messages.MaxLength) return Results.Problem(statusCode: 400, title: TextTitle);
        return WolverineContinue.Result();
    }

    /// <summary>
    /// Posts as the authenticated caller. There is no way to name another author. Who answers is
    /// decided here (<see cref="Meshstead.Addressing.Addressing"/>): each planned turn is recorded and cascaded as a
    /// <see cref="RunTurn"/> through the outbox; optional ones wait out the debounce. It takes the session because it locks the
    /// chat's stream (the gate has already decided), and 404 if the chat was closed (deleted) while it waited for the lock.
    /// </summary>
    [WolverinePost("/api/threads/{threadId}/messages")]
    public static async Task<(IResult, OutgoingMessages)> Post(Guid threadId, PostMessage cmd, [NotBody] Room room, [NotBody] Person caller,
        IDocumentSession session, TimeProvider clock, EngagementSettings engagement, CancellationToken ct)
    {
        // Several writers share a thread stream (people posting, the turn runner); the exclusive
        // fetch locks it, so appends serialize and the engagement read here is the current one. Locked here, after the gate, not by
        // [WriteAggregate(LoadStyle = Exclusive)]: that loads the stream before Load has decided, so a caller who may not post would take the chat's lock.
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        // The thread may have been closed (deleted) between the gate and the lock: it takes no post then.
        if (stream.Aggregate is not { Closed: false } thread) return (Results.NotFound(), []);
        var now = clock.GetUtcNow();
        var text = cmd.Text!; // Validate refused a null
        var posted = new MessagePosted(
            Guid.NewGuid(), threadId, room.Id, room.OrgId,
            AuthorKind.Person, caller.Id.ToString(), text,
            Scope.Room(new RoomId(room.Id)).ToString(), [], [], false,
            now, null);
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
        return (Results.Accepted($"/api/threads/{threadId}/messages", new MessageAccepted(posted.MessageId)), cascade);
    }
}
