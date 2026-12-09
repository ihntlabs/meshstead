using Meshstead.Orgs;
using Meshstead.Skills;
using static Meshstead.Core.Tests.Skills.SkillTestWorld;

namespace Meshstead.Core.Tests.Skills;

/// <summary>The one rule for where a skill is used (skills spec §4, §10.1, §10.7) and the text a reach is stored as.</summary>
public class SkillReachTests
{
    private static bool Usable(Skill skill, SkillUse use, OrgSnapshot? org = null) => SkillReach.Usable(skill, use, org ?? Snapshot());

    [Fact]
    public void a_room_skill_is_usable_only_in_its_room_by_people_in_it()
    {
        var skill = InRoom(Shared);

        Usable(skill, Use(Shared, Member, OtherMember)).ShouldBeTrue("the control: its room, everyone in it");
        Usable(skill, Use(OtherShared, Member, OtherMember)).ShouldBeFalse("another room the same people are in");
        Usable(skill, Use(Shared, Member, Admin)).ShouldBeFalse("its room, with an audience member who is not in it");
    }

    [Fact]
    public void a_library_skill_assigned_to_an_agent_is_usable_in_every_room_of_that_agent()
    {
        var skill = LibrarySkill(allAgents: false, Helper.Value);

        Usable(skill, Use(Shared, Member, OtherMember)).ShouldBeTrue();
        Usable(skill, Use(OtherShared, Member)).ShouldBeTrue("a room the skill was never written in");
        Usable(skill, Use(MemberPrivate, Member)).ShouldBeTrue("a private chat");
        Usable(skill, Use(null, Member)).ShouldBeTrue("a background job has no room");

        Usable(skill, new SkillUse(Org, OtherAgent, Shared, Set(Member, OtherMember))).ShouldBeFalse("another agent's turn");
    }

    [Fact]
    public void a_skill_of_another_org_is_never_usable()
    {
        var skill = LibrarySkill(allAgents: false, Helper.Value);
        skill.OrgId = Guid.NewGuid();

        Usable(skill, Use(Shared, Member)).ShouldBeFalse();
        Usable(LibrarySkill(allAgents: false, Helper.Value), Use(Shared, Member)).ShouldBeTrue("the control: the same skill of this org");
    }

    [Fact]
    public void a_use_judged_against_another_orgs_snapshot_is_refused()
    {
        var skill = LibrarySkill(allAgents: false, Helper.Value);
        Usable(skill, Use(Shared, Member)).ShouldBeTrue("the control: the use is of this org");

        Usable(skill, new SkillUse(OtherOrg, Helper, Shared, Set(Member))).ShouldBeFalse();
    }

    [Fact]
    public void a_deleted_skill_is_never_usable()
    {
        var skill = InRoom(Shared);
        Usable(skill, Use(Shared, Member)).ShouldBeTrue("the control: live");

        skill.DeletedAt = DateTimeOffset.UtcNow;

        Usable(skill, Use(Shared, Member)).ShouldBeFalse();
    }

    [Fact]
    public void someone_who_left_the_room_no_longer_uses_its_skills()
    {
        var skill = InRoom(Shared);
        var before = Snapshot();
        var after = Snapshot(sharedMembers: Set(Member));

        Usable(skill, Use(Shared, Member, OtherMember), before).ShouldBeTrue("the control: both are in the room");
        Usable(skill, Use(Shared, Member, OtherMember), after).ShouldBeFalse("one has left");
        Usable(skill, Use(Shared, Member), after).ShouldBeTrue("the one who stayed");
    }

    [Theory]
    [InlineData("empty audience")]
    [InlineData("unknown person")]
    [InlineData("missing room")]
    [InlineData("room gone")]
    [InlineData("")]
    [InlineData("room:x")]
    [InlineData("person:7d9a7c43-33aa-4a2d-9d52-7a1c3e2f9b10")]
    [InlineData("Agent")]
    public void an_empty_audience_an_unknown_person_a_missing_room_or_an_unreadable_reach_uses_nothing(string what)
    {
        // Each row: the skill and use with the one fault, then the same pair with it mended (the control).
        var (skill, use, mendedSkill, mendedUse, org) = what switch
        {
            "empty audience" => (LibrarySkill(allAgents: true), Use(Shared), LibrarySkill(allAgents: true), Use(Shared, Member), Snapshot()),
            "unknown person" => (LibrarySkill(allAgents: true), Use(Shared, Member, Stranger), LibrarySkill(allAgents: true), Use(Shared, Member), Snapshot()),
            "missing room" => (InRoom(Shared), Use(null, Member, OtherMember), InRoom(Shared), Use(Shared, Member, OtherMember), Snapshot()),
            "room gone" => (InRoom(Shared), Use(Shared, Member, OtherMember), InRoom(Shared), Use(Shared, Member, OtherMember), Snapshot(without: [Shared])),
            _ => (SkillAt(what), Use(Shared, Member, OtherMember), LibrarySkill(allAgents: true), Use(Shared, Member, OtherMember), Snapshot()),
        };

        Usable(mendedSkill, mendedUse).ShouldBeTrue("the control: the fault mended");
        Usable(skill, use, org).ShouldBeFalse();
    }

    [Fact]
    public void visible_asks_the_same_question_for_one_person_in_the_skills_own_room()
    {
        var skill = InRoom(Shared);
        SkillReach.Visible(skill, Member, Snapshot()).ShouldBeTrue("a person in its room");
        SkillReach.Visible(skill, Admin, Snapshot()).ShouldBeFalse("an admin who is not in its room");

        var lib = LibrarySkill(allAgents: true);
        SkillReach.Visible(lib, Admin, Snapshot()).ShouldBeTrue("all-agents library skill is seen by anyone in the org");
        SkillReach.Visible(lib, Stranger, Snapshot()).ShouldBeFalse("someone not in the org");
        SkillReach.Visible(SkillAt("room:x"), Member, Snapshot()).ShouldBeFalse("an unreadable reach");

        var memberSkill = InRoom(MemberPrivate, privateTo: Member.Value);
        SkillReach.Visible(memberSkill, Member, Snapshot()).ShouldBeTrue("the person of the private room");
        SkillReach.Visible(memberSkill, OtherMember, Snapshot()).ShouldBeFalse("another member: only Share reaches other people");
    }

    [Fact]
    public void visible_if_live_is_visible_with_the_removal_set_aside_and_nothing_else()
    {
        var skill = InRoom(Shared);
        var org = Snapshot();
        SkillReach.VisibleIfLive(skill, Member, org).ShouldBeTrue("a live skill: the same as Visible");
        SkillReach.Visible(skill, Member, org).ShouldBeTrue();

        skill.DeletedAt = DateTimeOffset.UtcNow;
        SkillReach.Visible(skill, Member, org).ShouldBeFalse("a removed skill is seen by no one");
        SkillReach.VisibleIfLive(skill, Member, org).ShouldBeTrue("as if live: in its room");
        SkillReach.VisibleIfLive(skill, Admin, org).ShouldBeFalse("not in its room");
    }

    [Fact]
    public void reach_text_round_trips()
    {
        SkillReach.Library.ToString().ShouldBe("library");
        SkillReach.TryParse("library", out var libReach).ShouldBeTrue();
        libReach.ShouldBe(SkillReach.Library);
        libReach.Kind.ShouldBe(SkillReachKind.Library);

        var id = Guid.Parse("0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");
        var room = SkillReach.InRoom(new RoomId(id));
        room.ToString().ShouldBe("room:0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");
        SkillReach.TryParse(room.ToString(), out var parsed).ShouldBeTrue();
        parsed.ShouldBe(room);
        parsed.Kind.ShouldBe(SkillReachKind.Room);
        parsed.Room.ShouldBe(id);

        foreach (var bad in new[]
        {
            null, "", "agent", "org", "room:", "room:x", "Library", "LIBRARY", "library ", "room:" + id.ToString("N"), "person:" + id,
            "room: " + id, "room:" + id + " ", "room:" + id + "\n", "room:" + id.ToString().ToUpperInvariant(),
        })
        {
            SkillReach.TryParse(bad, out _).ShouldBeFalse($"'{bad}'");
        }
    }

    [Fact]
    public void a_skill_use_is_read_from_the_turn()
    {
        var ctx = new TurnContext(
            Org, Shared, new ThreadId(Guid.NewGuid()), Member, Set(Member, OtherMember), Helper, null, [], new TurnId(Guid.NewGuid()));

        var use = SkillUse.Of(ctx);

        use.Org.ShouldBe(Org);
        use.Agent.ShouldBe(Helper);
        use.Room.ShouldBe(Shared);
        use.Audience.ShouldBe(ctx.Audience);
    }

    [Fact]
    public void a_bundled_skill_is_usable_by_people_of_the_org_and_by_nobody_else()
    {
        var org = Snapshot();

        SkillReach.BundledUsable(Use(Shared, Member, OtherMember), org).ShouldBeTrue("the control: people of the org");
        SkillReach.BundledUsable(Use(null, Member), org).ShouldBeTrue("a job with no room");

        SkillReach.BundledUsable(Use(Shared), org).ShouldBeFalse("nobody listening");
        SkillReach.BundledUsable(Use(Shared, Member, Stranger), org).ShouldBeFalse("someone who is not in the org");
        SkillReach.BundledUsable(Use(Shared, Member, OtherMember), Snapshot(org: OtherOrg)).ShouldBeFalse("an org that is not the use's");
    }

    [Fact]
    public void a_library_skill_is_usable_only_when_all_agents_or_the_turning_agent_is_assigned()
    {
        var all = LibrarySkill(allAgents: true);
        Usable(all, Use(Shared, Member)).ShouldBeTrue("allAgents: helper");
        Usable(all, new SkillUse(Org, OtherAgent, Shared, Set(Member))).ShouldBeTrue("allAgents: other agent");

        var assigned = LibrarySkill(allAgents: false, Helper.Value);
        Usable(assigned, Use(Shared, Member)).ShouldBeTrue("assigned to helper");
        Usable(assigned, new SkillUse(Org, OtherAgent, Shared, Set(Member))).ShouldBeFalse("not assigned to other-helper");

        var none = LibrarySkill(allAgents: false);
        Usable(none, Use(Shared, Member)).ShouldBeFalse("fail closed when no agents are assigned");

        var badAgent = LibrarySkill(allAgents: true);
        badAgent.Agent = Helper.Value;
        Usable(badAgent, Use(Shared, Member)).ShouldBeFalse("library skill must have empty Agent sentinel");
    }

    [Fact]
    public void a_library_skill_visibility_respects_admin_all_agents_and_group_access()
    {
        var groupA = Guid.NewGuid();
        var groupB = Guid.NewGuid();
        var org = Snapshot(groupMembers: new Dictionary<Guid, IReadOnlySet<PersonId>>
        {
            [groupA] = Set(Member),
            [groupB] = Set(OtherMember),
        });
        var agents = new[]
        {
            AgentDef(Helper.Value, groupA),
            AgentDef(OtherAgent.Value, groupB),
        };

        // Admin sees all library skills even with no assigned agents.
        var emptyLibSkill = LibrarySkill(allAgents: false);
        SkillReach.Visible(emptyLibSkill, Admin, org, agents).ShouldBeTrue("admin sees unassigned library skill");
        SkillReach.Visible(emptyLibSkill, Member, org, agents).ShouldBeFalse("member does not see unassigned library skill");

        // AllAgents is visible to every org member, never to strangers.
        var allSkill = LibrarySkill(allAgents: true);
        SkillReach.Visible(allSkill, Member, org, agents).ShouldBeTrue("member sees allAgents library skill");
        SkillReach.Visible(allSkill, Outsider, org, agents).ShouldBeTrue("outsider in org sees allAgents library skill");
        SkillReach.Visible(allSkill, Stranger, org, agents).ShouldBeFalse("stranger outside org never sees library skill");

        // Assigned to Helper (groupA): Member sees it, OtherMember & Outsider do not.
        var helperSkill = LibrarySkill(allAgents: false, Helper.Value);
        SkillReach.Visible(helperSkill, Member, org, agents).ShouldBeTrue("member has group access to helper");
        SkillReach.Visible(helperSkill, OtherMember, org, agents).ShouldBeFalse("otherMember lacks group access to helper");
        SkillReach.Visible(helperSkill, Outsider, org, agents).ShouldBeFalse("outsider lacks group access");
        SkillReach.Visible(helperSkill, Member, org, agents: null).ShouldBeFalse("fail closed without agent definitions");

        // Deleted library skill is hidden from Visible, but VisibleIfLive still applies group/admin rules.
        helperSkill.DeletedAt = DateTimeOffset.UtcNow;
        SkillReach.Visible(helperSkill, Admin, org, agents).ShouldBeFalse("deleted library skill is hidden");
        SkillReach.Visible(helperSkill, Member, org, agents).ShouldBeFalse("deleted library skill is hidden");
        SkillReach.VisibleIfLive(helperSkill, Admin, org, agents).ShouldBeTrue("admin VisibleIfLive");
        SkillReach.VisibleIfLive(helperSkill, Member, org, agents).ShouldBeTrue("member VisibleIfLive");
        SkillReach.VisibleIfLive(helperSkill, OtherMember, org, agents).ShouldBeFalse("otherMember VisibleIfLive");
    }
}
