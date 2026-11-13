using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public static class AdminThreadDeletionsEndpoint
{
    /// <summary>The org's deleted chats, newest first, at most 200, as stored: ids, times and counts, never a title or text.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/thread-deletions")]
    public static async Task<IReadOnlyList<ThreadDeletion>> Get(ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        return await session.Query<ThreadDeletion>()
            .Where(d => d.OrgId == caller.OrgId)
            .OrderByDescending(d => d.RequestedAt)
            .Take(200)
            .ToListAsync(ct);
    }
}
