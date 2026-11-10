namespace Porchlight.Rooms;

public enum AuthorKind { Person, Agent }

public sealed record ThreadStarted(Guid ThreadId, Guid RoomId, Guid CircleId, string Title, Guid StartedBy);

/// <summary>
/// A message in a thread. <see cref="AuthorId"/> is a PersonId (as a guid string) or an AgentId slug,
/// always taken from the authenticated author, never from the text. An agent's reply carries
/// <see cref="InReplyTo"/>: the message its turn answered.
/// </summary>
public sealed record MessagePosted(
    Guid MessageId,
    Guid ThreadId,
    Guid RoomId,
    Guid CircleId,
    AuthorKind AuthorKind,
    string AuthorId,
    string Text,
    string Scope,
    List<string> Tags,
    List<Guid> SharedWith,
    bool GuestVisible,
    DateTimeOffset At,
    Guid? TurnId,
    Guid? InReplyTo = null);

public enum TurnMode { Required, Optional }

public sealed record TurnStarted(Guid TurnId, Guid Speaker, string Agent, Guid TriggerMessageId, TurnMode Mode = TurnMode.Required);
public sealed record TurnCompleted(Guid TurnId);
public sealed record TurnFailed(Guid TurnId, string Reason);

public enum DisengageReason { Dismissed, Idle, Drift }

/// <summary>An agent starts listening in a thread: it was named there.</summary>
public sealed record AgentEngaged(string Agent, Guid By, Guid TriggerMessageId, DateTimeOffset At);

/// <summary>An agent stops listening. <see cref="By"/> is the person who sent it away, if anyone.</summary>
public sealed record AgentDisengaged(string Agent, DisengageReason Reason, Guid? By, DateTimeOffset At);

/// <summary>A turn was decided on when a message was posted. The newest per agent wins the debounce.</summary>
public sealed record TurnQueued(Guid TurnId, string Agent, Guid TriggerMessageId, TurnMode Mode);

/// <summary>
/// An optional turn that posted nothing: the agent chose silence, or (<see cref="Reason"/>
/// "sent-away") it was sent away while it was thinking.
/// </summary>
public sealed record TurnPassed(Guid TurnId, string? Reason = null);

/// <summary>A queued turn that never ran. Reasons: "superseded", "not-engaged".</summary>
public sealed record TurnSkipped(Guid TurnId, string Agent, Guid TriggerMessageId, string Reason);
