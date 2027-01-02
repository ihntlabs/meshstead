using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Web.Chat;

/// <summary>
/// A room as a list shows it. <see cref="CanManage"/> says whether the caller may change it (its owner, or an admin, for a
/// shared room). The trailing fields are optional, so an older client reads it as before.
/// </summary>
public sealed record RoomView(Guid Id, RoomKind Kind, string Name, List<string> Agents, List<Guid> People, Guid? Owner = null,
    bool CanManage = false, DateTimeOffset? ArchivedAt = null, Guid? ArchivedBy = null, bool OpenToOrg = false,
    int UnreadCount = 0, NotificationLevel NotificationLevel = NotificationLevel.All, DateTimeOffset? MutedUntil = null,
    Guid? MainThreadId = null, Guid? GroupId = null, bool OpenToGroup = false, DateTimeOffset? LastActivityAt = null,
    bool AllowMemberYolo = true, DateTimeOffset? PinnedAt = null, Guid? FolderId = null, string? FolderName = null,
    int ChatRetentionDays = 0)
{
    public static RoomView For(Room room, Person caller, string? displayName = null, int unreadCount = 0,
        NotificationLevel notificationLevel = NotificationLevel.All, DateTimeOffset? mutedUntil = null,
        DateTimeOffset? lastActivityAt = null, DateTimeOffset? pinnedAt = null, Guid? folderId = null,
        string? folderName = null) =>
        new(room.Id, room.Kind, displayName ?? room.Name, room.Agents, room.People, room.Owner,
            room.Kind == RoomKind.Shared && (room.Owner == caller.Id || caller.Role == OrgRole.Admin), room.ArchivedAt, room.ArchivedBy,
            room.Kind == RoomKind.Shared && room.OpenToOrg, unreadCount, notificationLevel, mutedUntil, room.MainThreadId,
            room.Kind == RoomKind.Shared ? room.GroupId : null,
            room.Kind == RoomKind.Shared && room.GroupId is not null && room.OpenToGroup, lastActivityAt,
            room.Kind != RoomKind.Shared || room.AllowMemberYolo, pinnedAt, folderId, folderName,
            room.ChatRetentionDays);
}
