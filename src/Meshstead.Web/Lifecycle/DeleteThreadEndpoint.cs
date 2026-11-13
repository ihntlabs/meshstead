using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

/// <summary>What a delete answers: when it was asked for, and when it finished (null while the erase is still to run).</summary>
public sealed record ThreadDeletionView(Guid ThreadId, DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt)
{
    public static ThreadDeletionView Of(ThreadDeletion d) => new(d.Id, d.RequestedAt, d.CompletedAt);
}

public static class DeleteThreadEndpoint
{
    public const string WorkspaceGoesWithRoomTitle = "A room's workspace goes with the room, not with one chat.";

    /// <summary>
    /// Deletes a chat for everyone in it (<see cref="ThreadDeleteAuthority"/>). A delete already asked for answers 202 as it
    /// did, to whoever asked or an admin of its org, and 404 to anyone else. Otherwise: 404 for someone neither in the room
    /// nor an admin of a shared room, and for a chat that is not there or already closed; 403 for someone in the room who
    /// may not; 400 for <paramref name="clearWorkspace"/> in a shared room. Then, in one commit under the thread's lock: the
    /// thread is closed (<see cref="ThreadCloser.Close"/>), its <see cref="ThreadDeletion"/> stored, and
    /// <see cref="DeleteThread"/> published. From that commit the chat answers 404 everywhere. 202.
    /// </summary>
    [WolverineDelete("/api/threads/{threadId}")]
    public static async Task<(IResult, OutgoingMessages)> Delete(Guid threadId, ClaimsPrincipal user, IDocumentSession session,
        IConversationReader reader, TimeProvider clock, CancellationToken ct, bool clearWorkspace = false)
    {
        var none = new OutgoingMessages();
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.LoadAsync<ThreadDeletion>(threadId, ct) is { } asked) return (Again(asked, caller), none);

        var thread = await session.LoadAsync<ConversationThread>(threadId, ct);
        if (thread is null or { Closed: true }) return (Results.NotFound(), none);
        var room = await session.LoadAsync<Room>(thread.RoomId, ct);
        if (room is null || room.Gone || room.OrgId != caller.OrgId) return (Results.NotFound(), none);
        var inRoom = room.People.Contains(caller.Id);
        if (!inRoom && !(room.Kind == RoomKind.Shared && caller.Role == OrgRole.Admin)) return (Results.NotFound(), none);

        var startedBy = await ThreadStarter.OfAsync(session, thread, ct);
        if (!ThreadDeleteAuthority.CanDelete(caller, room, startedBy)) return (Results.StatusCode(StatusCodes.Status403Forbidden), none);
        if (clearWorkspace && room.Kind == RoomKind.Shared)
            return (Results.Problem(statusCode: 400, title: WorkspaceGoesWithRoomTitle), none);

        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        // Another delete may have closed it while this one waited for the lock: it committed its record with the close.
        if (await session.LoadAsync<ThreadDeletion>(threadId, ct) is { } raced) return (Again(raced, caller), none);
        var now = clock.GetUtcNow();
        if (!ThreadCloser.Close(stream, caller.Id, now)) return (Results.NotFound(), none);

        var deletion = new ThreadDeletion
        {
            Id = threadId,
            OrgId = room.OrgId,
            RoomId = room.Id,
            RequestedBy = caller.Id,
            RequestedAt = now,
            ClearedWorkspace = clearWorkspace,
            Messages = await reader.CountMessagesAsync(threadId, ct),
            Turns = await session.Query<TurnRecord>().CountAsync(t => t.ThreadId == threadId, ct),
        };
        session.Insert(deletion);
        return (Accepted(deletion), [new DeleteThread(threadId)]);
    }

    /// <summary>A delete already asked for: as it answered, to whoever asked or an admin of its org; 404 to anyone else.</summary>
    private static IResult Again(ThreadDeletion asked, Person caller) =>
        asked.RequestedBy == caller.Id || (caller.Role == OrgRole.Admin && caller.OrgId == asked.OrgId) ? Accepted(asked) : Results.NotFound();

    private static IResult Accepted(ThreadDeletion d) => Results.Accepted((string?)null, ThreadDeletionView.Of(d));
}
