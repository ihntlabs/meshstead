using System.Security.Claims;
using Marten;
using Porchlight.Addressing;
using Porchlight.Agents;
using Porchlight.Circles;
using Porchlight.Rooms;
using Porchlight.Turns;
using Wolverine;
using Porchlight.Web.Auth;
using Wolverine.Http;

namespace Porchlight.Web.Chat;

public sealed record StartThread(string? Title);
public sealed record ThreadCreated(Guid ThreadId);
public sealed record ThreadView(Guid Id, string Title, DateTimeOffset StartedAt, IReadOnlyList<Listening> Listening);
public sealed record PostMessage(string? Text);
public sealed record MessageAccepted(Guid MessageId);
public sealed record MessageView(Guid MessageId, Guid ThreadId, AuthorKind AuthorKind, string AuthorId, string AuthorName, string Text, DateTimeOffset At, Guid? TurnId);

public static class Messages
{
    public const int MaxLength = 64_000;
    public const int MaxTitleLength = 200;
}

public static class ListThreadsEndpoint
{
    [WolverineGet("/api/rooms/{roomId}/threads")]
    public static async Task<IReadOnlyList<ThreadView>?> Get(Guid roomId, ClaimsPrincipal user, IQuerySession session, EngagementSettings engagement,
        TimeProvider clock, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberRoomAsync(roomId, caller, ct) is not { } room) return null;
        var now = clock.GetUtcNow();
        var threads = await session.Query<ConversationThread>()
            .Where(t => t.RoomId == roomId)
            .OrderByDescending(t => t.StartedAt)
            .ToListAsync(ct);
        return threads.Select(t => new ThreadView(t.Id, t.Title, t.StartedAt, ListeningView.For(t, room, engagement, now))).ToList();
    }
}

public static class StartThreadEndpoint
{
    [WolverinePost("/api/rooms/{roomId}/threads")]
    public static async Task<IResult> Post(Guid roomId, StartThread cmd, ClaimsPrincipal user, IDocumentSession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var room = await session.MemberRoomAsync(roomId, caller, ct);
        if (room is null) return Results.NotFound();

        var title = string.IsNullOrWhiteSpace(cmd.Title) ? "New conversation" : cmd.Title.Trim();
        if (title.Length > Messages.MaxTitleLength)
            return Results.Problem(statusCode: 400, title: "A thread title is at most 200 characters.");

        var threadId = Guid.NewGuid();
        session.Events.StartStream<ConversationThread>(threadId, new ThreadStarted(threadId, room.Id, room.CircleId, title, caller.Id));
        return Results.Created($"/api/threads/{threadId}", new ThreadCreated(threadId));
    }
}

public static class ReadMessagesEndpoint
{
    /// <summary>History as the caller may see it: audience = {caller}, through the single read path.</summary>
    [WolverineGet("/api/threads/{threadId}/messages")]
    public static async Task<IReadOnlyList<MessageView>?> Get(Guid threadId, ClaimsPrincipal user, IQuerySession session,
        IConversationReader reader, ICircleSnapshotSource snapshots, CancellationToken ct, int last = 100)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberThreadAsync(threadId, caller, ct) is null) return null;

        var circle = await snapshots.GetAsync(new CircleId(caller.CircleId), ct);
        var records = await reader.ReadAsync(new ThreadId(threadId), new HashSet<PersonId> { new(caller.Id) }, circle, last, ct);
        var names = await AuthorNames.LoadAsync(session, caller.CircleId, ct);
        return records.Select(r => new MessageView(r.Id, r.ThreadId, r.AuthorKind, r.AuthorId, names.For(r), r.Text, r.At, r.TurnId)).ToList();
    }
}

public static class PostMessageEndpoint
{
    /// <summary>
    /// Posts as the authenticated caller. There is no way to name another author. Who answers is
    /// decided here (<see cref="Porchlight.Addressing.Addressing"/>): each planned turn is recorded and cascaded as a
    /// <see cref="RunTurn"/> through the outbox; optional ones wait out the debounce.
    /// </summary>
    [WolverinePost("/api/threads/{threadId}/messages")]
    public static async Task<(IResult, OutgoingMessages)> Post(Guid threadId, PostMessage cmd, ClaimsPrincipal user, IDocumentSession session, TimeProvider clock,
        EngagementSettings engagement, CancellationToken ct)
    {
        var none = new OutgoingMessages();
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberThreadAsync(threadId, caller, ct) is not { } found) return (Results.NotFound(), none);

        if (string.IsNullOrEmpty(cmd.Text) || cmd.Text.Length > Messages.MaxLength)
            return (Results.Problem(statusCode: 400, title: "A message is 1 to 64,000 characters."), none);

        var room = found.Room;
        // Several writers share a thread stream (people posting, the turn runner); the exclusive
        // fetch locks it, so appends serialize and the engagement read here is the current one.
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        var thread = stream.Aggregate ?? found.Thread;
        var now = clock.GetUtcNow();
        var posted = new MessagePosted(
            Guid.NewGuid(), threadId, room.Id, room.CircleId,
            AuthorKind.Person, caller.Id.ToString(), cmd.Text,
            Scope.Room(new RoomId(room.Id)).ToString(), [], [], false,
            now, null);
        stream.AppendOne(posted);

        var names = await AuthorNames.LoadAsync(session, room.CircleId, ct);
        var agents = room.Agents.Select(a => new RoomAgent(a, names.Agent(a))).ToList();
        var otherPeople = room.People.Where(p => p != caller.Id).Select(names.Person).ToList();
        var decision = Porchlight.Addressing.Addressing.Decide(cmd.Text, room.Kind, agents, otherPeople, thread.Engaged, now, engagement);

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

public static class SendAwayEndpoint
{
    /// <summary>Anyone in the room can send a listening agent away. Idempotent; posts nothing into the thread.</summary>
    [WolverinePost("/api/threads/{threadId}/agents/{agentId}/send-away")]
    public static async Task<(IResult, OutgoingMessages)> Post(Guid threadId, string agentId, ClaimsPrincipal user, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var none = new OutgoingMessages();
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberThreadAsync(threadId, caller, ct) is null) return (Results.NotFound(), none);

        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        if (stream.Aggregate?.Engaged.ContainsKey(agentId) != true) return (Results.NoContent(), none);

        stream.AppendOne(new AgentDisengaged(agentId, DisengageReason.Dismissed, caller.Id, clock.GetUtcNow()));
        return (Results.NoContent(), new OutgoingMessages { new EngagementChanged(threadId) });
    }
}

internal sealed class AuthorNames(Dictionary<Guid, string> people, Dictionary<string, string> agents)
{
    public static async Task<AuthorNames> LoadAsync(IQuerySession session, Guid circleId, CancellationToken ct)
    {
        var people = await session.Query<Person>().Where(p => p.CircleId == circleId).ToListAsync(ct);
        var agents = await session.Query<AgentDefinition>().Where(a => a.CircleId == circleId).ToListAsync(ct);
        return new AuthorNames(people.ToDictionary(p => p.Id, p => p.DisplayName), agents.ToDictionary(a => a.Id, a => a.DisplayName));
    }

    public string Person(Guid id) => people.TryGetValue(id, out var n) ? n : "Someone";
    public string Agent(string id) => agents.TryGetValue(id, out var n) ? n : id;

    public string For(MessageRecord r) => r.AuthorKind switch
    {
        AuthorKind.Person when Guid.TryParse(r.AuthorId, out var id) && people.TryGetValue(id, out var n) => n,
        AuthorKind.Agent when agents.TryGetValue(r.AuthorId, out var n) => n,
        _ => "Someone",
    };
}
