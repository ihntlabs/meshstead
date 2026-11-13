using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Lifecycle;

public static class HideThreadEndpoint
{
    /// <summary>The member gate (<see cref="RoomAccess.MemberOfThreadAsync"/>): a continue for someone in the chat's room, otherwise an empty 404.</summary>
    public static Task<(IResult, Room?, Person)> LoadAsync(Guid threadId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, user, ct);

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
