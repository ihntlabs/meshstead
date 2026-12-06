namespace Meshstead.Rooms;

/// <summary>
/// Per-person read cursor for a single thread, used to compute unread badges.
/// </summary>
public sealed class ThreadReadCursor
{
    /// <summary><see cref="IdFor"/> of the person and the thread.</summary>
    public string Id { get; set; } = "";
    public Guid PersonId { get; set; }
    public Guid ThreadId { get; set; }
    public Guid RoomId { get; set; }
    public DateTimeOffset LastReadAt { get; set; }
    public Guid? LastReadMessageId { get; set; }

    public static string IdFor(Guid person, Guid thread) => HiddenThread.IdFor(person, thread);

    /// <summary>
    /// Returns true if <paramref name="thread"/> has a message newer than <paramref name="cursor"/>.
    /// </summary>
    public static bool IsUnread(ConversationThread thread, ThreadReadCursor? cursor)
    {
        if (thread.LastMessageAt is not { } lastMessageAt)
            return false;
        if (cursor is null)
            return true;
        if (lastMessageAt > cursor.LastReadAt)
            return true;
        return lastMessageAt == cursor.LastReadAt
            && thread.LastMessageId is not null
            && cursor.LastReadMessageId != thread.LastMessageId;
    }
}
