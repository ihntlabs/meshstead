using System.Security.Claims;
using Marten;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public static class UnhideThreadEndpoint
{
    /// <summary>
    /// Brings a chat the caller hid back into their own list; unhiding one that is not hidden is fine. 404 for someone
    /// not in it. 204.
    /// </summary>
    [WolverineDelete("/api/threads/{threadId}/hidden")]
    public static async Task<IResult> Delete(Guid threadId, ClaimsPrincipal user, IDocumentSession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberThreadAsync(threadId, caller, ct) is null) return Results.NotFound();

        session.Delete(new HiddenThread { Id = HiddenThread.IdFor(caller.Id, threadId) });
        return Results.NoContent();
    }
}
