namespace Meshstead.Rooms;

/// <summary>Per-person notification preference for a room or thread.</summary>
public enum NotificationLevel
{
    All,
    MentionsOnly,
    Muted,
}

/// <summary>Per-person notification preference for a single thread.</summary>
public sealed class ThreadNotificationPref
{
    /// <summary><see cref="IdFor"/> of the person and the thread.</summary>
    public string Id { get; set; } = "";
    public Guid PersonId { get; set; }
    public Guid ThreadId { get; set; }
    public Guid RoomId { get; set; }
    public NotificationLevel Level { get; set; } = NotificationLevel.All;
    public DateTimeOffset? MutedUntil { get; set; }

    public static string IdFor(Guid person, Guid thread) => HiddenThread.IdFor(person, thread);

    /// <summary>
    /// Resolves the effective notification level and expiry at <paramref name="now"/>,
    /// reverting expired timed mutes back to <see cref="NotificationLevel.All"/>.
    /// </summary>
    public (NotificationLevel Level, DateTimeOffset? MutedUntil) EffectiveAt(DateTimeOffset now) =>
        Level != NotificationLevel.All && MutedUntil is { } until && until <= now
            ? (NotificationLevel.All, null)
            : (Level, Level == NotificationLevel.All ? null : MutedUntil);
}

/// <summary>Per-person notification preference for a single room.</summary>
public sealed class RoomNotificationPref
{
    /// <summary><see cref="IdFor"/> of the person and the room.</summary>
    public string Id { get; set; } = "";
    public Guid PersonId { get; set; }
    public Guid RoomId { get; set; }
    public NotificationLevel Level { get; set; } = NotificationLevel.All;
    public DateTimeOffset? MutedUntil { get; set; }

    public static string IdFor(Guid person, Guid room) => HiddenThread.IdFor(person, room);

    /// <summary>
    /// Resolves the effective notification level and expiry at <paramref name="now"/>,
    /// reverting expired timed mutes back to <see cref="NotificationLevel.All"/>.
    /// </summary>
    public (NotificationLevel Level, DateTimeOffset? MutedUntil) EffectiveAt(DateTimeOffset now) =>
        Level != NotificationLevel.All && MutedUntil is { } until && until <= now
            ? (NotificationLevel.All, null)
            : (Level, Level == NotificationLevel.All ? null : MutedUntil);
}
