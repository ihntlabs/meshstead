using System.Diagnostics.CodeAnalysis;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Skills;

/// <summary>
/// Who may Share, Undo, Erase and Edit a skill. Pure: the caller loads the skill, the room and the caller. These ask who is in
/// the room, never <see cref="SkillReach.Visible"/> (which an agent's own skill passes for everyone in the org). Every act also checks
/// that what it was handed belongs together (the caller and the room are of the skill's org, the room is the skill's own, the
/// change is a version of the skill) and fails closed on a room that is gone (null, or being deleted) or a reach it cannot read.
/// </summary>
public static class SkillAuthority
{
    /// <summary>
    /// Share shows the content, so the caller must be in the room. A private room: only the person it was written for. A shared
    /// room: its owner or an admin. A skill that is not a room's cannot be shared.
    /// </summary>
    public static bool MayShare(Skill skill, Room? room, Person caller)
    {
        if (!SameOrg(skill, caller) || !InItsRoom(skill, room, caller)) return false;

        return room.Kind == RoomKind.Private
            ? skill.PrivateTo == caller.Id
            : room.Owner == caller.Id || caller.Role == OrgRole.Admin;
    }

    /// <summary>
    /// Sharing an agent's own skill to the shared org library: admin-only, and only from <c>agent</c> reach.
    /// </summary>
    public static bool MayShareToOrg(Skill skill, Person caller) =>
        SameOrg(skill, caller)
        && caller.Role == OrgRole.Admin
        && KindOf(skill) == SkillReachKind.Agent;

    /// <summary>
    /// Managing agent assignments on a shared org skill: admin-only, and only on <c>org</c> reach.
    /// </summary>
    public static bool MayManageSharing(Skill skill, Person caller) =>
        SameOrg(skill, caller)
        && caller.Role == OrgRole.Admin
        && KindOf(skill) == SkillReachKind.Org;

    /// <summary>
    /// A room's skill: anyone in the room. The agent's own: an admin, or the person who caused <paramref name="change"/> (for a
    /// Share, the person who shared it). Org-shared: strictly admin-only. <paramref name="change"/> must be a version of <paramref name="skill"/>.
    /// </summary>
    public static bool MayUndo(Skill skill, SkillVersion change, Room? room, Person caller)
    {
        if (!SameOrg(skill, caller) || change.SkillId != skill.Id) return false;

        return KindOf(skill) switch
        {
            SkillReachKind.Room => InItsRoom(skill, room, caller),
            SkillReachKind.Agent => caller.Role == OrgRole.Admin || change.Person == caller.Id,
            SkillReachKind.Org => caller.Role == OrgRole.Admin,
            _ => false,
        };
    }

    /// <summary>A room's skill: anyone in the room. The agent's own or org-shared: an admin.</summary>
    public static bool MayErase(Skill skill, Room? room, Person caller)
    {
        if (!SameOrg(skill, caller)) return false;

        return KindOf(skill) switch
        {
            SkillReachKind.Room => InItsRoom(skill, room, caller),
            SkillReachKind.Agent => caller.Role == OrgRole.Admin,
            SkillReachKind.Org => caller.Role == OrgRole.Admin,
            _ => false,
        };
    }

    /// <summary>Whoever may <see cref="MayErase">erase</see> a skill may change its words: in a room, its people; the agent's own, an admin.</summary>
    public static bool MayEdit(Skill skill, Room? room, Person caller) => MayErase(skill, room, caller);

    private static bool SameOrg(Skill skill, Person caller) => caller.OrgId == skill.OrgId;

    // An unreadable reach authorises nothing.
    private static SkillReachKind? KindOf(Skill skill) =>
        SkillReach.TryParse(skill.Reach, out var reach) ? reach.Kind : null;

    // The skill's own room, of its org, still there, with the caller in it.
    private static bool InItsRoom(Skill skill, [NotNullWhen(true)] Room? room, Person caller) =>
        SkillReach.TryParse(skill.Reach, out var reach)
        && reach.Kind == SkillReachKind.Room
        && room is { Gone: false }
        && room.Id == reach.Room
        && room.OrgId == skill.OrgId
        && room.People.Contains(caller.Id);
}
