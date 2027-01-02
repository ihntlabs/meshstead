namespace Meshstead.Rooms;

/// <summary>What happened to a room, for its notices and its audit trail.</summary>
public enum RoomEventKind { Created, OwnerChanged, Archived, Restored, AdminJoined, Renamed, PeopleChanged, AgentsChanged, Deleted, MachineReset, RetentionChanged }

/// <summary>
/// A one-line notice shown to the room ("{name} now looks after this room"). Ids only: names are filled in when it is
/// read. Never an event on a thread and never in a prompt. Deleted with the room.
/// </summary>
public sealed class RoomNotice
{
    public Guid Id { get; set; }
    public Guid RoomId { get; set; }
    public DateTimeOffset At { get; set; }
    public RoomEventKind Kind { get; set; }
    public Guid Actor { get; set; }
    /// <summary>Who it was done to: the new owner for <see cref="RoomEventKind.OwnerChanged"/>.</summary>
    public Guid? Subject { get; set; }
    /// <summary>Configured retention window in days for <see cref="RoomEventKind.RetentionChanged"/> (0 = keep indefinitely).</summary>
    public int? RetentionDays { get; set; }
}

/// <summary>
/// One change to a room, for admins. Ids only, never a name or a title. Kept after the room is deleted.
/// </summary>
public sealed class RoomAudit
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid RoomId { get; set; }
    public RoomEventKind Kind { get; set; }
    public Guid Actor { get; set; }
    /// <summary>Who it was done to: the new owner for <see cref="RoomEventKind.OwnerChanged"/>.</summary>
    public Guid? Subject { get; set; }
    public DateTimeOffset At { get; set; }
}

public static class RoomRecords
{
    /// <summary>The kinds the room is shown as a notice; every kind goes to the audit.</summary>
    private static readonly HashSet<RoomEventKind> Announced =
        [RoomEventKind.OwnerChanged, RoomEventKind.Archived, RoomEventKind.Restored, RoomEventKind.AdminJoined, RoomEventKind.MachineReset, RoomEventKind.RetentionChanged];

    /// <summary>
    /// The records of one change to <paramref name="room"/>, built and not stored: always a <see cref="RoomAudit"/>, and a
    /// <see cref="RoomNotice"/> too for <see cref="RoomEventKind.OwnerChanged"/>, <see cref="RoomEventKind.Archived"/>,
    /// <see cref="RoomEventKind.Restored"/>, <see cref="RoomEventKind.AdminJoined"/>, <see cref="RoomEventKind.MachineReset"/> and
    /// <see cref="RoomEventKind.RetentionChanged"/>.
    /// </summary>
    public static (RoomAudit Audit, RoomNotice? Notice) For(
        Room room,
        RoomEventKind kind,
        Guid actor,
        Guid? subject,
        DateTimeOffset at,
        int? retentionDays = null) =>
        (new RoomAudit { Id = Guid.NewGuid(), OrgId = room.OrgId, RoomId = room.Id, Kind = kind, Actor = actor, Subject = subject, At = at },
            Announced.Contains(kind)
                ? new RoomNotice { Id = Guid.NewGuid(), RoomId = room.Id, At = at, Kind = kind, Actor = actor, Subject = subject, RetentionDays = retentionDays }
                : null);
}
