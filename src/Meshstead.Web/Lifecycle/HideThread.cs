using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Lifecycle;

public static class HideThreadEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync"/>): a continue for someone in the chat's room, otherwise a 404 problem
    /// with the fixed RFC body. The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    public static ProblemDetails Validate(Guid threadId, [NotBody] Room room) =>
        room.MainThreadId == threadId
            ? Refusals.BadRequest("A room's main channel cannot be hidden.")
            : WolverineContinue.NoProblems;

    /// <summary>
    /// Hides a chat from the caller's own list (a preference: it deletes nothing and stops no turn). 404 for someone
    /// not in it; hiding it again is fine. 204.
    /// </summary>
    [WolverinePut("/api/threads/{threadId}/hidden"), EmptyResponse]
    public static Store<HiddenThread> Put(Guid threadId, [NotBody] Person caller, TimeProvider clock) =>
        Storage.Store(new HiddenThread
        {
            Id = HiddenThread.IdFor(caller.Id, threadId),
            PersonId = caller.Id,
            ThreadId = threadId,
            At = clock.GetUtcNow(),
        });
}
