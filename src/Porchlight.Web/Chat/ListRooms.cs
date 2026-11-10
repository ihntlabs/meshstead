using System.Security.Claims;
using Marten;
using Porchlight.Rooms;
using Porchlight.Web.Auth;
using Wolverine.Http;

namespace Porchlight.Web.Chat;

public static class ListRoomsEndpoint
{
    [WolverineGet("/api/rooms")]
    public static async Task<IReadOnlyList<RoomView>> Get(ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var rooms = await session.Query<Room>()
            .Where(r => r.CircleId == caller.CircleId && r.People.Contains(caller.Id))
            .OrderBy(r => r.Name)
            .ToListAsync(ct);
        return rooms.Select(r => new RoomView(r.Id, r.Kind, r.Name, r.Agents, r.People)).ToList();
    }
}
