using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class AdminRoomAuditEndpoint
{
    /// <summary>The org's room changes, newest first, at most 200, as stored: ids only, never a name. Kept after the room is deleted.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/room-audit")]
    public static async Task<IReadOnlyList<RoomAudit>> Get(ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        return await session.Query<RoomAudit>()
            .Where(a => a.OrgId == caller.OrgId)
            .OrderByDescending(a => a.At)
            .Take(200)
            .ToListAsync(ct);
    }
}
