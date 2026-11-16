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
    public void an_agents_own_skill_is_usable_in_every_room_of_that_agent_and_no_other_agents()
    {
        var skill = Own();

        Usable(skill, Use(Shared, Member, OtherMember)).ShouldBeTrue();
        Usable(skill, Use(OtherShared, Member)).ShouldBeTrue("a room the skill was never written in");
        Usable(skill, Use(MemberPrivate, Member)).ShouldBeTrue("a private chat");
        Usable(skill, Use(null, Member)).ShouldBeTrue("a background job has no room");

        Usable(skill, new SkillUse(Org, OtherAgent, Shared, Set(Member, OtherMember))).ShouldBeFalse("another agent's turn");
    }

    [Fact]
    public void a_skill_of_another_org_is_never_usable()
    {
        var skill = Own();
        skill.OrgId = Guid.NewGuid();

        Usable(skill, Use(Shared, Member)).ShouldBeFalse();
        Usable(Own(), Use(Shared, Member)).ShouldBeTrue("the control: the same skill of this org");
    }

    [Fact]
    public void a_use_judged_against_another_orgs_snapshot_is_refused()
    {
        var skill = Own();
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
    public void a_tag_rule_keeps_a_skill_from_an_audience_holding_someone_off_the_rule()
    {
        var skill = InRoom(Shared);
        skill.Tags = ["work"];
        var onlyMember = Snapshot(tagRules: [new TagRule("work", Set(Member))]);

        Usable(skill, Use(Shared, Member), onlyMember).ShouldBeTrue("the control: everyone listening is on the rule");
        Usable(skill, Use(Shared, Member, OtherMember), onlyMember).ShouldBeFalse("someone is off the rule");
    }

    [Fact]
    public void a_skill_written_without_a_guest_is_not_usable_while_a_guest_listens()
    {
        var withGuestRoom = InRoom(SharedWithGuest);
        withGuestRoom.WrittenWithoutGuest = true;

        Usable(withGuestRoom, Use(SharedWithGuest, Member, OtherMember)).ShouldBeTrue("the control: no guest listens");
        Usable(withGuestRoom, Use(SharedWithGuest, Member, Guest)).ShouldBeFalse("a guest listens");

        var writtenWithOne = InRoom(SharedWithGuest);
        Usable(writtenWithOne, Use(SharedWithGuest, Member, Guest)).ShouldBeTrue("the control: written with a guest listening");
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
            "empty audience" => (Own(), Use(Shared), Own(), Use(Shared, Member), Snapshot()),
            "unknown person" => (Own(), Use(Shared, Member, Stranger), Own(), Use(Shared, Member), Snapshot()),
            "missing room" => (InRoom(Shared), Use(null, Member, OtherMember), InRoom(Shared), Use(Shared, Member, OtherMember), Snapshot()),
            "room gone" => (InRoom(Shared), Use(Shared, Member, OtherMember), InRoom(Shared), Use(Shared, Member, OtherMember), Snapshot(without: [Shared])),
            _ => (SkillAt(what), Use(Shared, Member, OtherMember), SkillAt("agent"), Use(Shared, Member, OtherMember), Snapshot()),
        };

        Usable(mendedSkill, mendedUse).ShouldBeTrue("the control: the fault mended");
        Usable(skill, use, org).ShouldBeFalse();
        SkillReach.NoteUsable(skill, use, org).ShouldBeFalse();
    }

    [Fact]
    public void the_household_setting_widens_member_skills_and_never_reaches_a_guest()
    {
        var memberSkill = InRoom(MemberPrivate, privateTo: Member.Value);
        var off = Snapshot();
        var on = Snapshot(shareMemberSkills: true);

        // Off: another member does not get it. On: they do, in their own private chat and in a shared room.
        Usable(memberSkill, Use(OtherMemberPrivate, OtherMember), off).ShouldBeFalse("setting off");
        Usable(memberSkill, Use(OtherMemberPrivate, OtherMember), on).ShouldBeTrue("setting on, another member's private chat");
        Usable(memberSkill, Use(Shared, Member, OtherMember), on).ShouldBeTrue("setting on, a members-only shared room");
        Usable(memberSkill, Use(Shared, OtherMember), on).ShouldBeTrue("setting on, a shared room with one of them");

        // A guest listening: the household case's own guest test refuses (the skill was written with a guest, so line 3 does not).
        Usable(memberSkill, Use(SharedWithGuest, OtherMember, Guest), on).ShouldBeFalse("a guest listens");

        // The same, for a skill written without a guest: line 3 refuses it too and stays a second wall.
        var noGuestWhenWritten = InRoom(MemberPrivate, privateTo: Member.Value);
        noGuestWhenWritten.WrittenWithoutGuest = true;
        Usable(noGuestWhenWritten, Use(SharedWithGuest, OtherMember, Guest), on).ShouldBeFalse("written without a guest, a guest listens");

        // A guest's own skill, an imported one, and one whose reach is not its writer's private room.
        var guestSkill = InRoom(GuestPrivate, privateTo: Guest.Value);
        Usable(guestSkill, Use(OtherMemberPrivate, OtherMember), on).ShouldBeFalse("a guest's own skill");

        var imported = InRoom(MemberPrivate, privateTo: Member.Value);
        imported.Imported = true;
        Usable(imported, Use(OtherMemberPrivate, OtherMember), on).ShouldBeFalse("an imported skill");

        var notTheWritersRoom = InRoom(Shared, privateTo: Member.Value);
        Usable(notTheWritersRoom, Use(OtherMemberPrivate, OtherMember), on).ShouldBeFalse("a shared room's skill is not a private chat's");

        var noWriter = InRoom(MemberPrivate);
        Usable(noWriter, Use(OtherMemberPrivate, OtherMember), on).ShouldBeFalse("no recorded writer");

        // The writer's private room is gone from the org (deleted): its skills are used nowhere, though the setting is on.
        var roomGone = Snapshot(shareMemberSkills: true, without: [MemberPrivate]);
        Usable(memberSkill, Use(OtherMemberPrivate, OtherMember), on).ShouldBeTrue("the control: the writer's private room is there");
        Usable(memberSkill, Use(OtherMemberPrivate, OtherMember), roomGone).ShouldBeFalse("the writer's private room is gone");

        // A writer who is no longer in the org (their private room still listed).
        var leftRoom = new RoomId(Meshstead.Rooms.Room.PrivateRoomId(Stranger, Helper));
        var leaverSkill = InRoom(leftRoom, privateTo: Stranger.Value);
        Usable(leaverSkill, Use(OtherMemberPrivate, OtherMember), Snapshot(shareMemberSkills: true, extraRooms: [leftRoom]))
            .ShouldBeFalse("the writer is not in the org");

        // Notes never travel, in any of these.
        SkillReach.NoteUsable(memberSkill, Use(OtherMemberPrivate, OtherMember), on).ShouldBeFalse("a note, another member's private chat");
        SkillReach.NoteUsable(memberSkill, Use(Shared, Member, OtherMember), on).ShouldBeFalse("a note, a shared room");
        SkillReach.NoteUsable(memberSkill, Use(SharedWithGuest, OtherMember, Guest), on).ShouldBeFalse("a note, a guest listens");
        SkillReach.NoteUsable(guestSkill, Use(OtherMemberPrivate, OtherMember), on).ShouldBeFalse("a note, a guest's own skill");
        SkillReach.NoteUsable(imported, Use(OtherMemberPrivate, OtherMember), on).ShouldBeFalse("a note, an imported skill");
    }

    [Fact]
    public void a_note_is_usable_only_in_its_own_room()
    {
        var skill = InRoom(Shared);

        SkillReach.NoteUsable(skill, Use(Shared, Member, OtherMember), Snapshot()).ShouldBeTrue("the control: its room");
        SkillReach.NoteUsable(skill, Use(OtherShared, Member, OtherMember), Snapshot()).ShouldBeFalse("another room");
        SkillReach.NoteUsable(skill, Use(Shared, Member, Admin), Snapshot()).ShouldBeFalse("someone listens who is not in it");

        // The agent's own skill has no note to show anywhere, though the skill is usable everywhere.
        var own = Own();
        Usable(own, Use(Shared, Member)).ShouldBeTrue();
        SkillReach.NoteUsable(own, Use(Shared, Member), Snapshot()).ShouldBeFalse();
    }

    [Fact]
    public void a_note_keeps_the_same_tag_and_guest_rules_as_its_skill()
    {
        var skill = InRoom(Shared);
        skill.Tags = ["work"];
        var onlyMember = Snapshot(tagRules: [new TagRule("work", Set(Member))]);
        SkillReach.NoteUsable(skill, Use(Shared, Member), onlyMember).ShouldBeTrue("the control: the room's one on the rule, alone");
        SkillReach.NoteUsable(skill, Use(Shared, Member, OtherMember), onlyMember).ShouldBeFalse("someone is off the rule");

        var written = InRoom(SharedWithGuest);
        written.WrittenWithoutGuest = true;
        SkillReach.NoteUsable(written, Use(SharedWithGuest, Member, OtherMember), Snapshot()).ShouldBeTrue("the control: no guest");
        SkillReach.NoteUsable(written, Use(SharedWithGuest, Member, Guest), Snapshot()).ShouldBeFalse("a guest listens");
    }

    [Fact]
    public void visible_asks_the_same_question_for_one_person_in_the_skills_own_room()
    {
        var skill = InRoom(Shared);
        SkillReach.Visible(skill, Member, Snapshot()).ShouldBeTrue("a person in its room");
        SkillReach.Visible(skill, Admin, Snapshot()).ShouldBeFalse("an admin who is not in its room");

        var own = Own();
        SkillReach.Visible(own, Admin, Snapshot()).ShouldBeTrue("the agent's own skill is seen by anyone in the org");
        SkillReach.Visible(own, Stranger, Snapshot()).ShouldBeFalse("someone not in the org");
        SkillReach.Visible(SkillAt("room:x"), Member, Snapshot()).ShouldBeFalse("an unreadable reach");

        var memberSkill = InRoom(MemberPrivate, privateTo: Member.Value);
        SkillReach.Visible(memberSkill, OtherMember, Snapshot()).ShouldBeFalse("household off");
        SkillReach.Visible(memberSkill, OtherMember, Snapshot(shareMemberSkills: true)).ShouldBeTrue("household on, another room of the same agent");
        SkillReach.Visible(memberSkill, Guest, Snapshot(shareMemberSkills: true)).ShouldBeFalse("never a guest");
    }

    [Fact]
    public void reach_text_round_trips()
    {
        SkillReach.Agent.ToString().ShouldBe("agent");
        SkillReach.TryParse("agent", out var agent).ShouldBeTrue();
        agent.ShouldBe(SkillReach.Agent);
        agent.Kind.ShouldBe(SkillReachKind.Agent);

        var id = Guid.Parse("0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");
        var room = SkillReach.InRoom(new RoomId(id));
        room.ToString().ShouldBe("room:0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");
        SkillReach.TryParse(room.ToString(), out var parsed).ShouldBeTrue();
        parsed.ShouldBe(room);
        parsed.Kind.ShouldBe(SkillReachKind.Room);
        parsed.Room.ShouldBe(id);

        foreach (var bad in new[]
        {
            null, "", "room:", "room:x", "Agent", "AGENT", "agent ", "room:" + id.ToString("N"), "person:" + id,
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
        SkillReach.BundledUsable(Use(SharedWithGuest, Member, Guest), org).ShouldBeTrue("a guest uses it as the agent's own");
        SkillReach.BundledUsable(Use(null, Member), org).ShouldBeTrue("a job with no room");

        SkillReach.BundledUsable(Use(Shared), org).ShouldBeFalse("nobody listening");
        SkillReach.BundledUsable(Use(Shared, Member, Stranger), org).ShouldBeFalse("someone who is not in the org");
        SkillReach.BundledUsable(Use(Shared, Member, OtherMember), Snapshot(org: OtherOrg)).ShouldBeFalse("an org that is not the use's");
    }
}
