namespace Porchlight.Rooms;

public enum AuthorKind { Person, Agent }

public sealed record ThreadStarted(Guid ThreadId, Guid RoomId, Guid CircleId, string Title, Guid StartedBy);

/// <summary>
/// A message in a thread. <see cref="AuthorId"/> is a PersonId (as a guid string) or an AgentId slug,
/// always taken from the authenticated author, never from the text.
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
    Guid? TurnId);

public sealed record TurnStarted(Guid TurnId, Guid Speaker, string Agent, Guid TriggerMessageId);
public sealed record TurnCompleted(Guid TurnId);
public sealed record TurnFailed(Guid TurnId, string Reason);
