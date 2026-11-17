using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class AdminRoomsEndpoint
{
    /// <summary>
    /// Every shared room in the org, for managing membership. Private rooms and rooms being deleted are never listed. The caller is
    /// the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/rooms")]
    public static async Task<IReadOnlyList<RoomView>> Get([NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var rooms = await session.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.Kind == RoomKind.Shared && r.DeletingAt == null)
            .OrderBy(r => r.Name)
            .ToListAsync(ct);
        return rooms.Select(r => RoomView.For(r, caller)).ToList();
    }
}
