using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Skills;
using static Meshstead.Core.Tests.Skills.SkillTestWorld;

namespace Meshstead.Core.Tests.Skills;

/// <summary>Who may Share, Undo and Erase a skill (skills spec §10.4, §10.7; plan ruling R-S1).</summary>
public class SkillAuthorityTests
{
    private static Person AdminPerson => PersonOf(Admin, OrgRole.Admin);
    private static Person MemberPerson => PersonOf(Member, OrgRole.Member);
    private static Person OtherMemberPerson => PersonOf(OtherMember, OrgRole.Member);
    /// <summary>A member of the org who is in none of the rooms these tests use.</summary>
    private static Person OutsiderPerson => PersonOf(Outsider, OrgRole.Member);

    private static SkillVersion ChangeBy(Skill skill, PersonId? person) =>
        new() { Id = Guid.NewGuid(), SkillId = skill.Id, Person = person?.Value };

    [Fact]
    public void only_the_person_shares_a_private_chats_skill()
    {
        var skill = InRoom(MemberPrivate, privateTo: Member.Value);
        var room = PrivateRoom(MemberPrivate, Member);

        SkillAuthority.MayShare(skill, room, MemberPerson).ShouldBeTrue("the control: the person it was written for");
        SkillAuthority.MayShare(skill, room, AdminPerson).ShouldBeFalse("an admin is not in a private chat");
        SkillAuthority.MayShare(skill, room, OtherMemberPerson).ShouldBeFalse("another member");

        // Even listed in the room, an admin or another member is not the person the skill was written for.
        var oddlyListed = PrivateRoom(MemberPrivate, Member, Admin, OtherMember);
        SkillAuthority.MayShare(skill, oddlyListed, AdminPerson).ShouldBeFalse("an admin listed in the room");
        SkillAuthority.MayShare(skill, oddlyListed, OtherMemberPerson).ShouldBeFalse("another member listed in the room");

        var noWriter = InRoom(MemberPrivate);
        SkillAuthority.MayShare(noWriter, room, MemberPerson).ShouldBeFalse("a skill with no recorded writer");
    }

    [Fact]
    public void a_shared_rooms_skill_is_shared_by_its_owner_or_an_admin_in_the_room()
    {
        var skill = InRoom(Shared);
        var room = SharedRoom(Shared, Member.Value, Member, OtherMember, Admin);

        SkillAuthority.MayShare(skill, room, MemberPerson).ShouldBeTrue("the owner");
        SkillAuthority.MayShare(skill, room, AdminPerson).ShouldBeTrue("an admin in the room");
        SkillAuthority.MayShare(skill, room, OtherMemberPerson).ShouldBeFalse("a member who is not the owner");

        var adminNotInRoom = SharedRoom(Shared, Member.Value, Member, OtherMember);
        SkillAuthority.MayShare(skill, adminNotInRoom, AdminPerson).ShouldBeFalse("an admin who is not in the room cannot read what Share shows");

        var fallbackOwnerNotInRoom = SharedRoom(Shared, Admin.Value, Member, OtherMember);
        SkillAuthority.MayShare(skill, fallbackOwnerNotInRoom, AdminPerson).ShouldBeFalse("an owner who is not in the room");

        SkillAuthority.MayShare(Own(), room, AdminPerson).ShouldBeFalse("the agent's own skill is already shared");
    }

    [Fact]
    public void an_agents_own_skill_is_undone_by_an_admin_or_whoever_shared_it()
    {
        var skill = Own();
        var sharedByMember = ChangeBy(skill, Member);

        SkillAuthority.MayUndo(skill, sharedByMember, null, MemberPerson).ShouldBeTrue("the person who shared it");
        SkillAuthority.MayUndo(skill, sharedByMember, null, AdminPerson).ShouldBeTrue("an admin");
        SkillAuthority.MayUndo(skill, sharedByMember, null, OtherMemberPerson).ShouldBeFalse("another member");
        SkillAuthority.MayUndo(skill, ChangeBy(skill, null), null, OtherMemberPerson).ShouldBeFalse("a change nobody is recorded for");
    }

    [Fact]
    public void a_room_skill_is_undone_and_erased_by_anyone_in_its_room()
    {
        var skill = InRoom(Shared);
        var room = SharedRoom(Shared, Member.Value, Member, OtherMember);
        var change = ChangeBy(skill, Member);

        foreach (var inRoom in new[] { MemberPerson, OtherMemberPerson })
        {
            SkillAuthority.MayUndo(skill, change, room, inRoom).ShouldBeTrue("undo, a person in the room");
            SkillAuthority.MayErase(skill, room, inRoom).ShouldBeTrue("erase, a person in the room");
            SkillAuthority.MayEdit(skill, room, inRoom).ShouldBeTrue("edit, a person in the room");
        }

        foreach (var outside in new[] { AdminPerson, OutsiderPerson })
        {
            SkillAuthority.MayUndo(skill, change, room, outside).ShouldBeFalse($"undo, {outside.Role} not in the room");
            SkillAuthority.MayErase(skill, room, outside).ShouldBeFalse($"erase, {outside.Role} not in the room");
            SkillAuthority.MayEdit(skill, room, outside).ShouldBeFalse($"edit, {outside.Role} not in the room");
        }

        // The agent's own skill is erased by an admin only.
        SkillAuthority.MayErase(Own(), null, AdminPerson).ShouldBeTrue("an admin erases an agent's own skill");
        SkillAuthority.MayErase(Own(), null, MemberPerson).ShouldBeFalse("a member does not");
        SkillAuthority.MayEdit(Own(), null, AdminPerson).ShouldBeTrue("an admin edits an agent's own skill");
        SkillAuthority.MayEdit(Own(), null, MemberPerson).ShouldBeFalse("a member does not");
    }

    [Fact]
    public void a_room_that_is_gone_authorises_nothing()
    {
        var skill = InRoom(Shared, privateTo: Member.Value);
        var change = ChangeBy(skill, Member);
        var live = SharedRoom(Shared, Member.Value, Member, Admin);
        var deleting = SharedRoom(Shared, Member.Value, Member, Admin);
        deleting.DeletingAt = DateTimeOffset.UtcNow;

        SkillAuthority.MayShare(skill, live, MemberPerson).ShouldBeTrue("the control: the room is there");
        SkillAuthority.MayUndo(skill, change, live, MemberPerson).ShouldBeTrue();
        SkillAuthority.MayErase(skill, live, MemberPerson).ShouldBeTrue();

        foreach (var person in new[] { MemberPerson, AdminPerson })
        {
            SkillAuthority.MayShare(skill, null, person).ShouldBeFalse("share, no room");
            SkillAuthority.MayUndo(skill, change, null, person).ShouldBeFalse("undo, no room");
            SkillAuthority.MayErase(skill, null, person).ShouldBeFalse("erase, no room");

            SkillAuthority.MayShare(skill, deleting, person).ShouldBeFalse("share, room being deleted");
            SkillAuthority.MayUndo(skill, change, deleting, person).ShouldBeFalse("undo, room being deleted");
            SkillAuthority.MayErase(skill, deleting, person).ShouldBeFalse("erase, room being deleted");
        }
    }

    [Fact]
    public void an_unreadable_reach_authorises_nothing()
    {
        var skill = SkillAt("room:x");
        var room = SharedRoom(Shared, Member.Value, Member, Admin);

        SkillAuthority.MayShare(skill, room, AdminPerson).ShouldBeFalse();
        SkillAuthority.MayUndo(skill, ChangeBy(skill, Admin), room, AdminPerson).ShouldBeFalse();
        SkillAuthority.MayErase(skill, room, AdminPerson).ShouldBeFalse();
    }

    [Fact]
    public void a_caller_from_another_org_authorises_nothing()
    {
        var own = Own();
        var room = SharedRoom(Shared, Member.Value, Member, OtherMember, Admin);
        var roomSkill = InRoom(Shared);
        var outsider = PersonOf(Admin, OrgRole.Admin, OtherOrg);

        SkillAuthority.MayErase(own, null, AdminPerson).ShouldBeTrue("the control: this org's admin erases the agent's own skill");
        SkillAuthority.MayErase(own, null, outsider).ShouldBeFalse("erase, another org's admin");
        SkillAuthority.MayUndo(own, ChangeBy(own, Admin), null, outsider).ShouldBeFalse("undo, another org's admin");

        SkillAuthority.MayShare(roomSkill, room, AdminPerson).ShouldBeTrue("the control: this org's admin in the room shares it");
        SkillAuthority.MayShare(roomSkill, room, outsider).ShouldBeFalse("share, another org's admin listed in the room");
        SkillAuthority.MayErase(roomSkill, room, outsider).ShouldBeFalse("erase, another org's admin listed in the room");
    }

    [Fact]
    public void a_room_that_is_not_the_skills_own_authorises_nothing()
    {
        var skill = InRoom(Shared);
        var change = ChangeBy(skill, Member);
        var own = SharedRoom(Shared, Member.Value, Member, Admin);
        var other = SharedRoom(OtherShared, Admin.Value, Member, Admin);

        SkillAuthority.MayShare(skill, own, AdminPerson).ShouldBeTrue("the control: the skill's own room");
        SkillAuthority.MayUndo(skill, change, own, MemberPerson).ShouldBeTrue();
        SkillAuthority.MayErase(skill, own, AdminPerson).ShouldBeTrue();

        SkillAuthority.MayShare(skill, other, AdminPerson).ShouldBeFalse("share, another room the admin is in");
        SkillAuthority.MayUndo(skill, change, other, MemberPerson).ShouldBeFalse("undo, another room the person is in");
        SkillAuthority.MayErase(skill, other, AdminPerson).ShouldBeFalse("erase, another room the admin is in");
    }

    [Fact]
    public void a_room_of_another_org_authorises_nothing()
    {
        var skill = InRoom(Shared);
        var change = ChangeBy(skill, Member);
        var own = SharedRoom(Shared, Member.Value, Member, Admin);
        var elsewhere = SharedRoom(Shared, Member.Value, Member, Admin);
        elsewhere.OrgId = OtherOrg.Value;

        SkillAuthority.MayErase(skill, own, MemberPerson).ShouldBeTrue("the control: the same room of this org");
        SkillAuthority.MayShare(skill, elsewhere, AdminPerson).ShouldBeFalse();
        SkillAuthority.MayUndo(skill, change, elsewhere, MemberPerson).ShouldBeFalse();
        SkillAuthority.MayErase(skill, elsewhere, MemberPerson).ShouldBeFalse();
    }

    [Fact]
    public void a_change_of_another_skill_is_not_undone_here()
    {
        var roomSkill = InRoom(Shared);
        var own = Own();
        var room = SharedRoom(Shared, Member.Value, Member);
        var someOtherSkillsChange = new SkillVersion { Id = Guid.NewGuid(), SkillId = Guid.NewGuid(), Person = Member.Value };

        SkillAuthority.MayUndo(roomSkill, ChangeBy(roomSkill, Member), room, MemberPerson).ShouldBeTrue("the control: its own change");
        SkillAuthority.MayUndo(roomSkill, someOtherSkillsChange, room, MemberPerson).ShouldBeFalse("a room skill");

        SkillAuthority.MayUndo(own, ChangeBy(own, Member), null, AdminPerson).ShouldBeTrue("the control: the agent's own skill, its own change");
        SkillAuthority.MayUndo(own, someOtherSkillsChange, null, AdminPerson).ShouldBeFalse("the agent's own skill");
    }

    [Fact]
    public void org_sharing_and_mutations_are_strictly_admin_only()
    {
        var roomSkill = InRoom(Shared);
        var own = Own();
        var orgSkill = OrgSkill(allAgents: true);
        var memberChangeOnOrg = ChangeBy(orgSkill, Member);
        var adminChangeOnOrg = ChangeBy(orgSkill, Admin);
        var otherOrgAdmin = PersonOf(Admin, OrgRole.Admin, OtherOrg);

        // MayShareToOrg: Admin + agent reach only (no direct room -> org).
        SkillAuthority.MayShareToOrg(own, AdminPerson).ShouldBeTrue("admin shares agent skill to org");
        SkillAuthority.MayShareToOrg(own, MemberPerson).ShouldBeFalse("member cannot share to org");
        SkillAuthority.MayShareToOrg(roomSkill, AdminPerson).ShouldBeFalse("no direct room -> org promotion");
        SkillAuthority.MayShareToOrg(orgSkill, AdminPerson).ShouldBeFalse("already org reach");
        SkillAuthority.MayShareToOrg(own, otherOrgAdmin).ShouldBeFalse("other org admin");

        // MayManageSharing: Admin + org reach only.
        SkillAuthority.MayManageSharing(orgSkill, AdminPerson).ShouldBeTrue("admin manages org sharing");
        SkillAuthority.MayManageSharing(orgSkill, MemberPerson).ShouldBeFalse("member cannot manage org sharing");
        SkillAuthority.MayManageSharing(own, AdminPerson).ShouldBeFalse("not org reach");
        SkillAuthority.MayManageSharing(roomSkill, AdminPerson).ShouldBeFalse("not org reach");
        SkillAuthority.MayManageSharing(orgSkill, otherOrgAdmin).ShouldBeFalse("other org admin");

        // Org Edit, Erase, Undo: strictly Admin-only (even if Member authored the change).
        SkillAuthority.MayEdit(orgSkill, null, AdminPerson).ShouldBeTrue();
        SkillAuthority.MayEdit(orgSkill, null, MemberPerson).ShouldBeFalse();
        SkillAuthority.MayErase(orgSkill, null, AdminPerson).ShouldBeTrue();
        SkillAuthority.MayErase(orgSkill, null, MemberPerson).ShouldBeFalse();
        SkillAuthority.MayUndo(orgSkill, adminChangeOnOrg, null, AdminPerson).ShouldBeTrue();
        SkillAuthority.MayUndo(orgSkill, memberChangeOnOrg, null, AdminPerson).ShouldBeTrue();
        SkillAuthority.MayUndo(orgSkill, memberChangeOnOrg, null, MemberPerson).ShouldBeFalse("no demoted-author exception for org skills");
        SkillAuthority.MayEdit(orgSkill, null, otherOrgAdmin).ShouldBeFalse();
        SkillAuthority.MayErase(orgSkill, null, otherOrgAdmin).ShouldBeFalse();
        SkillAuthority.MayUndo(orgSkill, adminChangeOnOrg, null, otherOrgAdmin).ShouldBeFalse();
    }
}
