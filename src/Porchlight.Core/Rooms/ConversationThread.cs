using JasperFx.Events;

namespace Porchlight.Rooms;

/// <summary>Inline snapshot of a thread stream (stream id = ThreadId).</summary>
public sealed class ConversationThread
{
    public Guid Id { get; set; }
    public Guid RoomId { get; set; }
    public Guid CircleId { get; set; }
    public string Title { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public Guid? ActiveTurn { get; set; }
    /// <summary>Agents listening in this thread, by agent id.</summary>
    public Dictionary<string, Engagement> Engaged { get; set; } = [];
    /// <summary>The latest queued trigger message per agent (the debounce's "newest").</summary>
    public Dictionary<string, Guid> LastQueued { get; set; } = [];

    public static ConversationThread Create(IEvent<ThreadStarted> e) => new()
    {
        Id = e.Data.ThreadId,
        RoomId = e.Data.RoomId,
        CircleId = e.Data.CircleId,
        Title = e.Data.Title,
        StartedAt = e.Timestamp,
    };

    public void Apply(TurnStarted e) => ActiveTurn = e.TurnId;
    public void Apply(TurnCompleted e) { if (ActiveTurn == e.TurnId) ActiveTurn = null; }
    public void Apply(TurnFailed e) { if (ActiveTurn == e.TurnId) ActiveTurn = null; }
    public void Apply(TurnPassed e) { if (ActiveTurn == e.TurnId) ActiveTurn = null; }

    public void Apply(AgentEngaged e) =>
        Engaged[e.Agent] = new Engagement { EngagedAt = e.At, LastActivity = e.At, PeopleMessagesSince = 0 };

    public void Apply(AgentDisengaged e) => Engaged.Remove(e.Agent);

    public void Apply(TurnQueued e) => LastQueued[e.Agent] = e.TriggerMessageId;

    /// <summary>People's messages count towards drift; the agent's own post resets it and the idle clock.</summary>
    public void Apply(MessagePosted e)
    {
        if (e.AuthorKind == AuthorKind.Person)
        {
            foreach (var engagement in Engaged.Values) engagement.PeopleMessagesSince++;
        }
        else if (Engaged.TryGetValue(e.AuthorId, out var mine))
        {
            mine.LastActivity = e.At;
            mine.PeopleMessagesSince = 0;
        }
    }
}

public sealed class Engagement
{
    public DateTimeOffset EngagedAt { get; set; }
    /// <summary>Last time the agent was named or posted; the idle clock runs from here.</summary>
    public DateTimeOffset LastActivity { get; set; }
    /// <summary>People's messages since the agent was last named or last posted.</summary>
    public int PeopleMessagesSince { get; set; }
}
