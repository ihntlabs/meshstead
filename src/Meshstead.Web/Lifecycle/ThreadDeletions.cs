using Marten;
using Meshstead.Rooms;

namespace Meshstead.Web.Lifecycle;

/// <summary>Makes the <see cref="ThreadDeletion"/> that goes in the commit that closes a chat: one place for what it counts.</summary>
public static class ThreadDeletions
{
    /// <summary>
    /// The record for <paramref name="threadId"/>, asked for by <paramref name="by"/> at <paramref name="at"/>, with the chat's
    /// messages and turns counted (whoever may see them: ids and numbers only). Not stored: the caller stores it in the same
    /// commit as the close.
    /// </summary>
    public static async Task<ThreadDeletion> NewAsync(IQuerySession session, IConversationReader reader, Guid threadId, Guid orgId,
        Guid roomId, Guid by, DateTimeOffset at, bool clearWorkspace, CancellationToken ct) => new()
    {
        Id = threadId,
        OrgId = orgId,
        RoomId = roomId,
        RequestedBy = by,
        RequestedAt = at,
        ClearedWorkspace = clearWorkspace,
        Messages = await reader.CountMessagesAsync(threadId, ct),
        Turns = await session.Query<TurnRecord>().CountAsync(t => t.ThreadId == threadId, ct),
    };
}
