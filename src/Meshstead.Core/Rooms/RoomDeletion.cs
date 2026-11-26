namespace Meshstead.Rooms;

/// <summary>
/// The record that a room was deleted, kept after it is gone so a retry can find what it still has to do and admins can
/// tell it was done. Ids, times and counts only: no name, no title, no text. Stored in the commit that makes the room gone
/// (its id is the room's); <see cref="CompletedAt"/> and the counts are set in the commit that deletes the room itself.
/// </summary>
public sealed class RoomDeletion
{
    /// <summary>The room's id.</summary>
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid RequestedBy { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    /// <summary>When the last of the room's records was deleted, with the room itself; null until then.</summary>
    public DateTimeOffset? CompletedAt { get; set; }
    /// <summary>How many chats the room held when the delete was asked for.</summary>
    public int Chats { get; set; }
    /// <summary>How many shared lists went with the room.</summary>
    public int Lists { get; set; }
    /// <summary>How many standing approvals, whose target was the room, went with it.</summary>
    public int StandingApprovals { get; set; }
    /// <summary>
    /// When a delete asked for again last sent the erase again; null until one has. It bounds the re-sends to one per
    /// retry budget; a record stored before it existed reads null, and the bound then runs from <see cref="RequestedAt"/>.
    /// </summary>
    public DateTimeOffset? ResentAt { get; set; }
    /// <summary>The delete asked to forget what agents learned in the room too; its chats' records carry the same choice.</summary>
    public bool ForgetLearned { get; set; }
    /// <summary>The room's people when it was marked gone; null on a record stored before it existed (forgets, as then).</summary>
    public List<Guid>? KnownTo { get; set; }
}
