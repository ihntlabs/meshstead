using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ListRoomsEndpoint
{
    /// <summary>The rooms the caller is in, by name. The caller is the caller middleware's (<c>[NotBody] Person caller</c>).</summary>
    [WolverineGet("/api/rooms")]
    public static async Task<IReadOnlyList<RoomView>> Get([NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var rooms = await session.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.People.Contains(caller.Id) && r.DeletingAt == null)
            .OrderBy(r => r.Name)
            .ToListAsync(ct);
        return rooms.Select(r => RoomView.For(r, caller)).ToList();
    }
}
