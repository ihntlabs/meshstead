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

        SkillAuthority.MayShare(LibrarySkill(allAgents: false, Helper.Value), room, AdminPerson).ShouldBeFalse("a library skill is already shared");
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

        // A library skill is erased and edited by an admin only.
        var lib = LibrarySkill(allAgents: false, Helper.Value);
        SkillAuthority.MayErase(lib, null, AdminPerson).ShouldBeTrue("an admin erases a library skill");
        SkillAuthority.MayErase(lib, null, MemberPerson).ShouldBeFalse("a member does not");
        SkillAuthority.MayEdit(lib, null, AdminPerson).ShouldBeTrue("an admin edits a library skill");
        SkillAuthority.MayEdit(lib, null, MemberPerson).ShouldBeFalse("a member does not");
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
        var lib = LibrarySkill(allAgents: false, Helper.Value);
        var room = SharedRoom(Shared, Member.Value, Member, OtherMember, Admin);
        var roomSkill = InRoom(Shared);
        var outsider = PersonOf(Admin, OrgRole.Admin, OtherOrg);

        SkillAuthority.MayErase(lib, null, AdminPerson).ShouldBeTrue("the control: this org's admin erases the library skill");
        SkillAuthority.MayErase(lib, null, outsider).ShouldBeFalse("erase, another org's admin");
        SkillAuthority.MayUndo(lib, ChangeBy(lib, Admin), null, outsider).ShouldBeFalse("undo, another org's admin");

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
        var lib = LibrarySkill(allAgents: false, Helper.Value);
        var room = SharedRoom(Shared, Member.Value, Member);
        var someOtherSkillsChange = new SkillVersion { Id = Guid.NewGuid(), SkillId = Guid.NewGuid(), Person = Member.Value };

        SkillAuthority.MayUndo(roomSkill, ChangeBy(roomSkill, Member), room, MemberPerson).ShouldBeTrue("the control: its own change");
        SkillAuthority.MayUndo(roomSkill, someOtherSkillsChange, room, MemberPerson).ShouldBeFalse("a room skill");

        SkillAuthority.MayUndo(lib, ChangeBy(lib, Admin), null, AdminPerson).ShouldBeTrue("the control: the library skill, its own change");
        SkillAuthority.MayUndo(lib, someOtherSkillsChange, null, AdminPerson).ShouldBeFalse("the library skill");
    }

    [Fact]
    public void library_sharing_and_mutations_are_strictly_admin_only()
    {
        var roomSkill = InRoom(Shared);
        var libSkill = LibrarySkill(allAgents: true);
        var memberChangeOnLib = ChangeBy(libSkill, Member);
        var adminChangeOnLib = ChangeBy(libSkill, Admin);
        var otherOrgAdmin = PersonOf(Admin, OrgRole.Admin, OtherOrg);

        // MayManageSharing: Admin + library reach only.
        SkillAuthority.MayManageSharing(libSkill, AdminPerson).ShouldBeTrue("admin manages library sharing");
        SkillAuthority.MayManageSharing(libSkill, MemberPerson).ShouldBeFalse("member cannot manage library sharing");
        SkillAuthority.MayManageSharing(roomSkill, AdminPerson).ShouldBeFalse("not library reach");
        SkillAuthority.MayManageSharing(libSkill, otherOrgAdmin).ShouldBeFalse("other org admin");

        // Library Edit, Erase, Undo: strictly Admin-only (even if Member authored the change).
        SkillAuthority.MayEdit(libSkill, null, AdminPerson).ShouldBeTrue();
        SkillAuthority.MayEdit(libSkill, null, MemberPerson).ShouldBeFalse();
        SkillAuthority.MayErase(libSkill, null, AdminPerson).ShouldBeTrue();
        SkillAuthority.MayErase(libSkill, null, MemberPerson).ShouldBeFalse();
        SkillAuthority.MayUndo(libSkill, adminChangeOnLib, null, AdminPerson).ShouldBeTrue();
        SkillAuthority.MayUndo(libSkill, memberChangeOnLib, null, AdminPerson).ShouldBeTrue();
        SkillAuthority.MayUndo(libSkill, memberChangeOnLib, null, MemberPerson).ShouldBeFalse("no demoted-author exception for library skills");
        SkillAuthority.MayEdit(libSkill, null, otherOrgAdmin).ShouldBeFalse();
        SkillAuthority.MayErase(libSkill, null, otherOrgAdmin).ShouldBeFalse();
        SkillAuthority.MayUndo(libSkill, adminChangeOnLib, null, otherOrgAdmin).ShouldBeFalse();
    }
}
