using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record AdminRoomView(Guid Id, RoomKind Kind, string Name, List<string> Agents, List<Guid> People, Guid? Owner = null,
    bool CanManage = false, DateTimeOffset? ArchivedAt = null, Guid? ArchivedBy = null, bool OpenToOrg = false,
    Guid? GroupId = null, bool OpenToGroup = false, bool AllowMemberYolo = true, int ChatRetentionDays = 0)
{
    public static AdminRoomView For(Room room, Person caller) =>
        new(room.Id, room.Kind, room.Name, room.Agents, room.People, room.Owner,
            room.Kind == RoomKind.Shared && (room.Owner == caller.Id || caller.Role == OrgRole.Admin),
            room.ArchivedAt, room.ArchivedBy, room.Kind == RoomKind.Shared && room.OpenToOrg,
            room.GroupId, room.GroupId is not null && room.OpenToGroup,
            room.Kind != RoomKind.Shared || room.AllowMemberYolo,
            room.ChatRetentionDays);
}

public static class AdminRoomsEndpoint
{
    /// <summary>
    /// Every shared room in the org, for managing membership. Private rooms and rooms being deleted are never listed. The caller is
    /// the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/rooms")]
    public static async Task<IReadOnlyList<AdminRoomView>> Get([NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var rooms = await session.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.Kind == RoomKind.Shared && r.DeletingAt == null)
            .OrderBy(r => r.Name)
            .ToListAsync(ct);
        return rooms.Select(r => AdminRoomView.For(r, caller)).ToList();
    }
}
