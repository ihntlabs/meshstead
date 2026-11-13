using System.Security.Claims;
using Marten;
using Meshstead.Addressing;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine;
using Meshstead.Web.Admin;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record PostMessage(string? Text);
public sealed record MessageAccepted(Guid MessageId);

public static class PostMessageEndpoint
{
    /// <summary>
    /// Posts as the authenticated caller. There is no way to name another author. Who answers is
    /// decided here (<see cref="Meshstead.Addressing.Addressing"/>): each planned turn is recorded and cascaded as a
    /// <see cref="RunTurn"/> through the outbox; optional ones wait out the debounce.
    /// </summary>
    [WolverinePost("/api/threads/{threadId}/messages")]
    public static async Task<(IResult, OutgoingMessages)> Post(Guid threadId, PostMessage cmd, ClaimsPrincipal user, IDocumentSession session, TimeProvider clock,
        EngagementSettings engagement, CancellationToken ct)
    {
        var none = new OutgoingMessages();
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberThreadAsync(threadId, caller, ct) is not { } found) return (Results.NotFound(), none);

        // An archived room is quiet. (A post that passed this just before the archive is harmless: no turn it queues will start.)
        if (found.Room.Archived) return (Results.Problem(statusCode: 409, title: SetRoomPeopleEndpoint.ArchivedTitle), none);

        if (string.IsNullOrEmpty(cmd.Text) || cmd.Text.Length > Messages.MaxLength)
            return (Results.Problem(statusCode: 400, title: "A message is 1 to 64,000 characters."), none);

        var room = found.Room;
        // Several writers share a thread stream (people posting, the turn runner); the exclusive
        // fetch locks it, so appends serialize and the engagement read here is the current one.
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        // The thread may have been closed (deleted) between the gate above and the lock: it takes no post then.
        if (stream.Aggregate is not { Closed: false } thread) return (Results.NotFound(), none);
        var now = clock.GetUtcNow();
        var posted = new MessagePosted(
            Guid.NewGuid(), threadId, room.Id, room.OrgId,
            AuthorKind.Person, caller.Id.ToString(), cmd.Text,
            Scope.Room(new RoomId(room.Id)).ToString(), [], [], false,
            now, null);
        stream.AppendOne(posted);

        var names = await AuthorNames.LoadAsync(session, room.OrgId, ct);
        var agents = room.Agents.Select(a => new RoomAgent(a, names.Agent(a))).ToList();
        var otherPeople = room.People.Where(p => p != caller.Id).Select(names.Person).ToList();
        var decision = Meshstead.Addressing.Addressing.Decide(cmd.Text, room.Kind, agents, otherPeople, thread.Engaged, now, engagement);

        var cascade = new OutgoingMessages { new BroadcastMessage(posted.MessageId) };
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
