using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Lifecycle;

public static class UnhideThreadEndpoint
{
    /// <summary>The member gate (<see cref="RoomAccess.MemberOfThreadAsync"/>): a continue for someone in the chat's room, otherwise an empty 404.</summary>
    public static Task<(IResult, Room?, Person)> LoadAsync(Guid threadId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, user, ct);

    /// <summary>
    /// Brings a chat the caller hid back into their own list; unhiding one that is not hidden is fine. 404 for someone
    /// not in it. 204.
    /// </summary>
    [WolverineDelete("/api/threads/{threadId}/hidden"), EmptyResponse]
    public static Delete<HiddenThread> Delete(Guid threadId, [NotBody] Person caller) =>
        Storage.Delete(new HiddenThread { Id = HiddenThread.IdFor(caller.Id, threadId) });
}
