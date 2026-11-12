using System.Security.Claims;
using Marten;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ListRoomsEndpoint
{
    [WolverineGet("/api/rooms")]
    public static async Task<IReadOnlyList<RoomView>> Get(ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var rooms = await session.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.People.Contains(caller.Id) && r.DeletingAt == null)
            .OrderBy(r => r.Name)
            .ToListAsync(ct);
        return rooms.Select(r => RoomView.For(r, caller)).ToList();
    }
}
