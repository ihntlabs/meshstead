using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class AdminRoomsEndpoint
{
    /// <summary>Every group room in the circle, for managing membership. Private rooms are never listed.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/rooms")]
    public static async Task<IReadOnlyList<RoomView>> Get(ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var rooms = await session.Query<Room>()
            .Where(r => r.CircleId == caller.CircleId && r.Kind == RoomKind.Group)
            .OrderBy(r => r.Name)
            .ToListAsync(ct);
        return rooms.Select(r => new RoomView(r.Id, r.Kind, r.Name, r.Agents, r.People)).ToList();
    }
}
