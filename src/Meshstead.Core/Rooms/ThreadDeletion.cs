namespace Meshstead.Rooms;

/// <summary>
/// The record that a chat was deleted, kept after it is gone so admins can be told how many there were. Ids, times and the
/// workspace flag only: no title, no text, no file name, no count of its messages or turns. A record stored before the counts and
/// the learned-memory flag were removed still has their keys in its JSON; they are ignored on load. Stored with the close, in the commit that publishes the erase;
/// <see cref="CompletedAt"/> is set in the erase's own commit.
/// </summary>
public sealed class ThreadDeletion
{
    /// <summary>The thread's id.</summary>
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid RoomId { get; set; }
    public Guid RequestedBy { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    /// <summary>When everything of the chat in the database, and its files on the core's disk, were gone; null until then.</summary>
    public DateTimeOffset? CompletedAt { get; set; }
    /// <summary>The person asked for the workspace to go too (a private room only).</summary>
    public bool ClearedWorkspace { get; set; }
    /// <summary>
    /// When a delete asked for again last sent the erase again; null until one has. It bounds the re-sends to one per
    /// retry budget; a record stored before it existed reads null, and the bound then runs from <see cref="RequestedAt"/>.
    /// </summary>
    public DateTimeOffset? ResentAt { get; set; }
    /// <summary>The delete asked to forget what agents learned here too; otherwise it is kept for <see cref="KnownTo"/>. The first ask wins.</summary>
    public bool ForgetLearned { get; set; }
    /// <summary>
    /// The chat's room's people when it closed: who may still use what agents learned from it. Null on a record stored before it existed,
    /// which the erase treats as forgetting, as it did then.
    /// </summary>
    public List<Guid>? KnownTo { get; set; }
}
