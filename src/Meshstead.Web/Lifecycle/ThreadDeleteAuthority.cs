using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Web.Lifecycle;

/// <summary>Who may delete a chat for everyone in it.</summary>
public static class ThreadDeleteAuthority
{
    /// <summary>
    /// In a private room, only its person: the room is theirs and the agent's, and an admin as such has no say in it. In a
    /// shared room: the person who started the chat while they are still in the room, the room's owner, or an admin of the
    /// org. Never anyone from another org.
    /// </summary>
    public static bool CanDelete(Person caller, Room room, Guid? startedBy)
    {
        if (caller.OrgId != room.OrgId) return false;
        var inRoom = room.People.Contains(caller.Id);
        if (room.Kind == RoomKind.Private) return inRoom;
        // Both callers reach here only for someone in the room (or an admin), so the starter's inRoom test cannot fail through
        // them today. It stays as defence in depth: a starter who has left must never delete because a new caller forgot to gate.
        return (inRoom && startedBy == caller.Id) || room.Owner == caller.Id || caller.Role == OrgRole.Admin;
    }
}
