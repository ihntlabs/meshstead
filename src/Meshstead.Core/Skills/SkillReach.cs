using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Skills;

/// <summary>The kinds of reach. Not stored as a number (the stored form is the text of <see cref="SkillReach"/>).</summary>
public enum SkillReachKind { Room, Agent, Org }

/// <summary>
/// Where a skill belongs: one room, the agent's own (every room of that agent), or org-wide shared across assigned agents.
/// Stored as text, forever: <c>agent</c>, <c>org</c>, or <c>room:&lt;guid, D format&gt;</c>. It is not a <see cref="Scope"/>.
/// </summary>
public readonly record struct SkillReach(SkillReachKind Kind, Guid Room)
{
    public static SkillReach Agent => new(SkillReachKind.Agent, Guid.Empty);

    public static SkillReach Org => new(SkillReachKind.Org, Guid.Empty);

    public static SkillReach InRoom(RoomId room) => new(SkillReachKind.Room, room.Value);

    public override string ToString() => Kind switch
    {
        SkillReachKind.Agent => "agent",
        SkillReachKind.Org => "org",
        _ => $"room:{Room:D}",
    };

    /// <summary>Reads stored text. Anything but exactly <c>agent</c>, <c>org</c>, or <c>room:&lt;guid&gt;</c> is false.</summary>
    public static bool TryParse(string? text, out SkillReach reach)
    {
        reach = default;
        if (text is null) return false;
        if (text == "agent") { reach = Agent; return true; }
        if (text == "org") { reach = Org; return true; }
        // The text is stored and compared as text (the LiveKey index, erasing a room's skills), so only the exact form
        // ToString writes is read: TryParseExact alone would also take surrounding spaces and upper-case hex.
        if (text.StartsWith("room:", StringComparison.Ordinal)
            && Guid.TryParseExact(text["room:".Length..], "D", out var room)
            && text == $"room:{room:D}")
        {
            reach = new SkillReach(SkillReachKind.Room, room);
            return true;
        }
        return false;
    }

    /// <summary>
    /// The one rule for where a skill is used: fails closed. True only when the skill is live, of this org and agent, every
    /// person in the (non-empty) audience is in the org, and its reach holds: the agent's own; or the room it was written in, which the audience is all in. Share is the only way a skill reaches
    /// other people.
    /// </summary>
    public static bool Usable(Skill skill, SkillUse use, OrgSnapshot org) => Usable(skill, use, org, evenIfRemoved: false);

    // The rule above; with evenIfRemoved, as if the skill were live (its tags, org, agent and reach still hold).
    private static bool Usable(Skill skill, SkillUse use, OrgSnapshot org, bool evenIfRemoved)
    {
        if (!Basics(skill, use, org, evenIfRemoved)) return false;
        if (!TryParse(skill.Reach, out var reach)) return false;

        return reach.Kind switch
        {
            SkillReachKind.Agent => true,
            SkillReachKind.Org => skill.Agent == ""
                && (skill.AllAgents || skill.SharedAgents.Contains(use.Agent.Value, StringComparer.Ordinal)),
            SkillReachKind.Room => InItsRoom(reach, use, org),
            _ => false,
        };
    }

    /// <summary>
    /// Whether <paramref name="viewer"/> may see the skill listed: <see cref="Usable"/> for that one person, in the skill's own
    /// room (any room, for the agent's own; or for <c>org</c> skills, admin, <see cref="Skill.AllAgents"/>, or group access to
    /// at least one live agent in <see cref="Skill.SharedAgents"/>).
    /// </summary>
    public static bool Visible(Skill skill, PersonId viewer, OrgSnapshot org, IReadOnlyList<AgentDefinition>? agents = null) =>
        Visible(skill, viewer, org, evenIfRemoved: false, agents);

    /// <summary>
    /// <see cref="Visible"/> judged as if the skill were live: a removed skill is seen by no one, but who may still act on it (erase
    /// it, undo its removal) is whoever would see it. The same as <see cref="Visible"/> for a live skill.
    /// </summary>
    public static bool VisibleIfLive(Skill skill, PersonId viewer, OrgSnapshot org, IReadOnlyList<AgentDefinition>? agents = null) =>
        Visible(skill, viewer, org, evenIfRemoved: true, agents);

    private static bool Visible(Skill skill, PersonId viewer, OrgSnapshot org, bool evenIfRemoved, IReadOnlyList<AgentDefinition>? agents)
    {
        if (!TryParse(skill.Reach, out var reach)) return false;
        if (reach.Kind == SkillReachKind.Org)
        {
            if ((skill.DeletedAt is not null && !evenIfRemoved)
                || skill.OrgId != org.Id.Value
                || skill.Agent != ""
                || !org.People.TryGetValue(viewer, out var role))
                return false;
            if (role == OrgRole.Admin || skill.AllAgents) return true;
            if (agents is null || agents.Count == 0 || skill.SharedAgents.Count == 0) return false;
            var assigned = skill.SharedAgents.ToHashSet(StringComparer.Ordinal);
            return agents.Any(a => a.OrgId == org.Id.Value && assigned.Contains(a.Id) && GroupAccess.CanAccessAgent(a, viewer, org));
        }

        if (!AgentId.TryParse(skill.Agent, out var agent)) return false;
        RoomId? room = reach.Kind == SkillReachKind.Room
            ? new RoomId(reach.Room)
            : null;
        return Usable(skill, new SkillUse(org.Id, agent, room, new HashSet<PersonId> { viewer }), org, evenIfRemoved);
    }

    /// <summary>
    /// Whether a bundled skill (reach <see cref="Agent"/>, no owner) may be used: the use is of this org, the audience is not
    /// empty and everyone in it is in the org. The one "may use" rule that has no stored skill to look at.
    /// </summary>
    public static bool BundledUsable(SkillUse use, OrgSnapshot org) =>
        use.Org == org.Id && use.Audience.Count > 0 && use.Audience.All(org.People.ContainsKey);

    // Lines 1 to 3 of the rule.
    private static bool Basics(Skill skill, SkillUse use, OrgSnapshot org, bool evenIfRemoved)
    {
        // The empty-audience test is deliberately also made by VisibilityPolicy.UsableFor below (pinned in its own tests): an empty
        // set passes every "everyone" check vacuously, so this rule does not rest on a helper's detail. Dropping either one alone
        // changes no result; dropping both does.
        var agentMatches = skill.Reach == "org"
            ? skill.Agent == ""
            : skill.Agent == use.Agent.Value;
        if ((skill.DeletedAt is not null && !evenIfRemoved)
            || use.Org != org.Id
            || skill.OrgId != org.Id.Value
            || !agentMatches
            || use.Audience.Count == 0)
            return false;

        // Everyone is in the org.
        return VisibilityPolicy.UsableFor(use.Audience, Visibility.Of(Scope.Org(org.Id)), org);
    }

    private static bool InItsRoom(SkillReach reach, SkillUse use, OrgSnapshot org) =>
        use.Room == new RoomId(reach.Room)
        && org.RoomMembers.TryGetValue(new RoomId(reach.Room), out var members)
        && use.Audience.All(members.Contains);
}

/// <summary>Who is using a skill: the org, the agent, the room (null when there is none) and everyone who hears the turn.</summary>
public sealed record SkillUse(OrgId Org, AgentId Agent, RoomId? Room, IReadOnlySet<PersonId> Audience)
{
    public static SkillUse Of(TurnContext ctx) => new(ctx.Org, ctx.Agent, ctx.Room, ctx.Audience);

    /// <summary>The one person whose private room with the agent this is, when the audience is exactly them; null anywhere else.</summary>
    public PersonId? PrivatePerson =>
        Audience.Count == 1 && Room is { } room && Rooms.Room.PrivateRoomId(Audience.Single(), Agent) == room.Value
            ? Audience.Single()
            : null;
}
