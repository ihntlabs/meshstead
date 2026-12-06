using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Chat;

public sealed record MarkThreadReadRequest(DateTimeOffset? LastReadAt = null, Guid? LastReadMessageId = null);

public static class MarkThreadReadEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync"/>): continues for someone in the thread's room,
    /// otherwise returns 404.
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(
        Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// Marks <paramref name="threadId"/> as read for the caller up to the requested timestamp/message (or now).
    /// </summary>
    [WolverinePut("/api/threads/{threadId}/read"), EmptyResponse]
    public static Store<ThreadReadCursor> Put(
        Guid threadId,
        MarkThreadReadRequest? cmd,
        [NotBody] ConversationThread thread,
        [NotBody] Room room,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var lastReadAt = cmd?.LastReadAt is { } requested && requested <= now ? requested : now;
        var lastReadMessageId = cmd?.LastReadMessageId ?? thread.LastMessageId;

        return Storage.Store(new ThreadReadCursor
        {
            Id = ThreadReadCursor.IdFor(caller.Id, thread.Id),
            PersonId = caller.Id,
            ThreadId = thread.Id,
            RoomId = room.Id,
            LastReadAt = lastReadAt,
            LastReadMessageId = lastReadMessageId,
        });
    }
}
