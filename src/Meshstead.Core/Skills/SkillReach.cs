using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Skills;

public enum SkillReachKind { Room, Agent }

/// <summary>
/// Where a skill belongs: one room, or the agent's own (every room of that agent). Stored as text, forever: <c>agent</c> or
/// <c>room:&lt;guid, D format&gt;</c>. It is not a <see cref="Scope"/>.
/// </summary>
public readonly record struct SkillReach(SkillReachKind Kind, Guid Room)
{
    public static SkillReach Agent => new(SkillReachKind.Agent, Guid.Empty);

    public static SkillReach InRoom(RoomId room) => new(SkillReachKind.Room, room.Value);

    public override string ToString() => Kind == SkillReachKind.Agent ? "agent" : $"room:{Room:D}";

    /// <summary>Reads stored text. Anything but exactly <c>agent</c> or <c>room:&lt;guid&gt;</c> is false.</summary>
    public static bool TryParse(string? text, out SkillReach reach)
    {
        reach = default;
        if (text is null) return false;
        if (text == "agent") { reach = Agent; return true; }
        if (text.StartsWith("room:", StringComparison.Ordinal)
            && Guid.TryParseExact(text["room:".Length..], "D", out var room))
        {
            reach = new SkillReach(SkillReachKind.Room, room);
            return true;
        }
        return false;
    }

    /// <summary>
    /// The one rule for where a skill is used: fails closed. True only when the skill is live, of this org and agent, every
    /// person in the (non-empty) audience is on its tag rules, no guest listens to a skill written without one, and its reach
    /// holds: the agent's own; or the room it was written in, which the audience is all in; or the household setting.
    /// </summary>
    public static bool Usable(Skill skill, SkillUse use, OrgSnapshot org)
    {
        if (!Basics(skill, use, org)) return false;
        if (!TryParse(skill.Reach, out var reach)) return false;

        if (reach.Kind == SkillReachKind.Agent) return true;

        return InItsRoom(reach, use, org) || Household(skill, reach, use, org);
    }

    /// <summary>
    /// Whether the skill's note (the specifics it was split from) is usable: the same checks as <see cref="Usable"/> but only
    /// in the skill's own room with everyone in it. Never the agent's own, never the household case.
    /// </summary>
    public static bool NoteUsable(Skill skill, SkillUse use, OrgSnapshot org)
    {
        if (!Basics(skill, use, org)) return false;
        return TryParse(skill.Reach, out var reach)
            && reach.Kind == SkillReachKind.Room
            && InItsRoom(reach, use, org);
    }

    /// <summary>
    /// Whether <paramref name="viewer"/> may see the skill listed: <see cref="Usable"/> for that one person, in the skill's own
    /// room (any room, for the agent's own and the household case).
    /// </summary>
    public static bool Visible(Skill skill, PersonId viewer, OrgSnapshot org)
    {
        if (!AgentId.TryParse(skill.Agent, out var agent)) return false;
        RoomId? room = TryParse(skill.Reach, out var reach) && reach.Kind == SkillReachKind.Room
            ? new RoomId(reach.Room)
            : null;
        return Usable(skill, new SkillUse(org.Id, agent, room, new HashSet<PersonId> { viewer }), org);
    }

    // Lines 1 to 3 of the rule.
    private static bool Basics(Skill skill, SkillUse use, OrgSnapshot org)
    {
        if (skill.DeletedAt is not null
            || skill.OrgId != org.Id.Value
            || skill.Agent != use.Agent.Value
            || use.Audience.Count == 0)
            return false;

        // Everyone is in the org and on every tag's rule. A guest may be in the audience: the next line is the guest rule.
        var visibility = new Visibility(
            Scope.Org(org.Id), skill.Tags.ToHashSet(), new HashSet<PersonId>(), GuestVisible: true);
        if (!VisibilityPolicy.UsableFor(use.Audience, visibility, org)) return false;

        return !(skill.WrittenWithoutGuest && use.Audience.Any(p => IsGuest(p, org)));
    }

    private static bool InItsRoom(SkillReach reach, SkillUse use, OrgSnapshot org) =>
        use.Room == new RoomId(reach.Room)
        && org.RoomMembers.TryGetValue(new RoomId(reach.Room), out var members)
        && use.Audience.All(members.Contains);

    // A member's skill from their private chat, used by another member, when an admin has turned the setting on.
    private static bool Household(Skill skill, SkillReach reach, SkillUse use, OrgSnapshot org)
    {
        if (!org.ShareMemberSkills || skill.Imported || skill.PrivateTo is not { } writer) return false;

        var author = new PersonId(writer);
        if (!org.People.TryGetValue(author, out var role) || role == OrgRole.Guest) return false;
        if (Meshstead.Rooms.Room.PrivateRoomId(author, use.Agent) != reach.Room) return false;

        return !use.Audience.Any(p => IsGuest(p, org));
    }

    private static bool IsGuest(PersonId person, OrgSnapshot org) =>
        org.People.TryGetValue(person, out var role) && role == OrgRole.Guest;
}

/// <summary>Who is using a skill: the org, the agent, the room (null when there is none) and everyone who hears the turn.</summary>
public sealed record SkillUse(OrgId Org, AgentId Agent, RoomId? Room, IReadOnlySet<PersonId> Audience)
{
    public static SkillUse Of(TurnContext ctx) => new(ctx.Org, ctx.Agent, ctx.Room, ctx.Audience);
}
