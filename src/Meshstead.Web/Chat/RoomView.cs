using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Web.Chat;

/// <summary>
/// A room as a list shows it. <see cref="CanManage"/> says whether the caller may change it (its owner, or an admin, for a
/// shared room). The trailing fields are optional, so an older client reads it as before.
/// </summary>
public sealed record RoomView(Guid Id, RoomKind Kind, string Name, List<string> Agents, List<Guid> People, Guid? Owner = null,
    bool CanManage = false, DateTimeOffset? ArchivedAt = null, Guid? ArchivedBy = null, bool OpenToOrg = false)
{
    public static RoomView For(Room room, Person caller) => new(room.Id, room.Kind, room.Name, room.Agents, room.People, room.Owner,
        room.Kind == RoomKind.Shared && (room.Owner == caller.Id || caller.Role == OrgRole.Admin), room.ArchivedAt, room.ArchivedBy,
        room.Kind == RoomKind.Shared && room.OpenToOrg);
}
