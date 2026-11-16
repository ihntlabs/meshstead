using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Skills;

/// <summary>
/// Who may Share, Undo and Erase a skill. Pure: the caller loads the skill, the room and the caller. These ask who is in
/// the room, never <see cref="SkillReach.Visible"/>, which the household setting widens to every member. A room that is
/// gone (null, or being deleted) authorises nothing.
/// </summary>
public static class SkillAuthority
{
    /// <summary>
    /// Share shows the content, so the caller must be in the room. A private room: only the person it was written for. A shared
    /// room: its owner or an admin. A skill that is not a room's cannot be shared.
    /// </summary>
    public static bool MayShare(Skill skill, Room? room, Person caller)
    {
        if (KindOf(skill) != SkillReachKind.Room || !InRoom(room, caller)) return false;

        return room!.Kind == RoomKind.Private
            ? skill.PrivateTo == caller.Id
            : room.Owner == caller.Id || caller.Role == OrgRole.Admin;
    }

    /// <summary>
    /// A room's skill: anyone in the room. The agent's own: an admin, or the person who caused <paramref name="change"/> (for a
    /// Share, the person who shared it).
    /// </summary>
    public static bool MayUndo(Skill skill, SkillVersion change, Room? room, Person caller) => KindOf(skill) switch
    {
        SkillReachKind.Room => InRoom(room, caller),
        SkillReachKind.Agent => caller.Role == OrgRole.Admin || change.Person == caller.Id,
        _ => false,
    };

    /// <summary>A room's skill: anyone in the room. The agent's own: an admin.</summary>
    public static bool MayErase(Skill skill, Room? room, Person caller) => KindOf(skill) switch
    {
        SkillReachKind.Room => InRoom(room, caller),
        SkillReachKind.Agent => caller.Role == OrgRole.Admin,
        _ => false,
    };

    // An unreadable reach authorises nothing.
    private static SkillReachKind? KindOf(Skill skill) =>
        SkillReach.TryParse(skill.Reach, out var reach) ? reach.Kind : null;

    private static bool InRoom(Room? room, Person caller) =>
        room is { Gone: false } && room.People.Contains(caller.Id);
}
