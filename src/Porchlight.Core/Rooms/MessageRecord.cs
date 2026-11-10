namespace Porchlight.Rooms;

/// <summary>One stored message, projected from <see cref="MessagePosted"/>. Read only through <see cref="IConversationReader"/>.</summary>
public sealed class MessageRecord
{
    /// <summary>The MessageId.</summary>
    public Guid Id { get; set; }
    public Guid ThreadId { get; set; }
    public Guid RoomId { get; set; }
    public Guid CircleId { get; set; }
    public AuthorKind AuthorKind { get; set; }
    public string AuthorId { get; set; } = "";
    public string Text { get; set; } = "";
    public string Scope { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public List<Guid> SharedWith { get; set; } = [];
    public bool GuestVisible { get; set; }
    public DateTimeOffset At { get; set; }
    public Guid? TurnId { get; set; }
    /// <summary>For an agent's reply: the message its turn answered.</summary>
    public Guid? InReplyTo { get; set; }
    /// <summary>Position in the thread stream; the authoritative order.</summary>
    public long Version { get; set; }

    /// <summary>Sentinel for an unparseable scope: an agent scope with no shares, which no person can see.</summary>
    private static readonly Scope Unreadable = Porchlight.Scope.Agent(new AgentId("unreadable-scope"));

    public Visibility ToVisibility()
    {
        // Fail closed: a scope we cannot parse is visible to nobody, shares included.
        if (!Porchlight.Scope.TryParse(Scope, out var scope))
            return Visibility.Of(Unreadable);

        return new Visibility(
            scope,
            Tags.ToHashSet(StringComparer.OrdinalIgnoreCase),
            SharedWith.Select(id => new PersonId(id)).ToHashSet(),
            GuestVisible);
    }
}
