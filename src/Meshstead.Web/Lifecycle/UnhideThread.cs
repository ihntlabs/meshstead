using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Lifecycle;

public static class UnhideThreadEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync"/>): a continue for someone in the chat's room, otherwise a 404 problem
    /// with the fixed RFC body. The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// Brings a chat the caller hid back into their own list; unhiding one that is not hidden is fine. 404 for someone
    /// not in it. 204.
    /// </summary>
    [WolverineDelete("/api/threads/{threadId}/hidden"), EmptyResponse]
    public static Delete<HiddenThread> Delete(Guid threadId, [NotBody] Person caller) =>
        Storage.Delete(new HiddenThread { Id = HiddenThread.IdFor(caller.Id, threadId) });
}
