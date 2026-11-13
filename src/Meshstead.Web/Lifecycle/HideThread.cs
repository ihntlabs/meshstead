using System.Security.Claims;
using Marten;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public static class HideThreadEndpoint
{
    /// <summary>
    /// Hides a chat from the caller's own list (a preference: it deletes nothing and stops no turn). 404 for someone
    /// not in it; hiding it again is fine. 204.
    /// </summary>
    [WolverinePut("/api/threads/{threadId}/hidden")]
    public static async Task<IResult> Put(Guid threadId, ClaimsPrincipal user, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberThreadAsync(threadId, caller, ct) is null) return Results.NotFound();

        session.Store(new HiddenThread
        {
            Id = HiddenThread.IdFor(caller.Id, threadId),
            PersonId = caller.Id,
            ThreadId = threadId,
            At = clock.GetUtcNow(),
        });
        return Results.NoContent();
    }
}
