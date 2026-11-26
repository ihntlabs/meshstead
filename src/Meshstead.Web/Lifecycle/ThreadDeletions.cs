using Meshstead.Rooms;

namespace Meshstead.Web.Lifecycle;

/// <summary>Makes the <see cref="ThreadDeletion"/> that goes in the commit that closes a chat: one place for what it holds.</summary>
public static class ThreadDeletions
{
    /// <summary>
    /// The record for <paramref name="threadId"/>, asked for by <paramref name="by"/> at <paramref name="at"/>: ids, the time and the
    /// workspace flag, and no count of anything the chat held. Not stored: the caller stores it in the same commit as the close.
    /// </summary>
    public static ThreadDeletion New(Guid threadId, Guid orgId, Guid roomId, Guid by, DateTimeOffset at, bool clearWorkspace,
        bool forgetLearned, IEnumerable<Guid>? knownTo) => new()
    {
        Id = threadId,
        OrgId = orgId,
        RoomId = roomId,
        RequestedBy = by,
        RequestedAt = at,
        ClearedWorkspace = clearWorkspace,
        ForgetLearned = forgetLearned,
        KnownTo = knownTo is null ? null : [.. knownTo],
    };
}
