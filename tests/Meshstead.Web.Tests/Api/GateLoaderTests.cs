using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Skills;
using Meshstead.Web.Skills;
using Microsoft.Extensions.DependencyInjection;
using Meshstead.Web.Admin;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The <c>LoadAsync</c> of an endpoint that Wolverine runs before it: called directly, against the database, with a principal
/// carrying a person. A caller who is refused is read nothing more than the gate needs, and what comes back for the endpoint
/// method holds only that. (What Wolverine does with the answer, and the wire it makes, are pinned in <c>WireSurfaceTests</c>.)
/// </summary>
[Collection("meshstead")]
public class GateLoaderTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static ClaimsPrincipal Principal(Guid person) =>
        new(new ClaimsIdentity([new Claim(ClaimsPrincipalExtensions.PersonClaim, person.ToString())], "test"));

    /// <summary>The caller as the caller middleware hands a converted loader: a <see cref="Person"/> read from the store (the loader reads no caller itself).</summary>
    private async Task<Person> PersonAsync(Guid id)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<Person>(id)).ShouldNotBeNull();
    }

    /// <summary>An admin, the room's owner, a member of the room, and an outsider; the room holds two chats, the first started by the owner.</summary>
    private sealed record Org(Guid Admin, Guid Owner, Guid Member, Guid Outsider, Guid Room, Guid OwnerThread);

    private async Task<Org> OrgAsync()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var owner = (await f.AddPersonAsync(admin, "Owner")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;
        await f.CreateAgentAsync(admin);
        var room = await f.CreateSharedRoomAsync(owner, "Room display name", [owner, member], ["jules"]);
        var ownerThread = await f.StartThreadAsync(owner, room, "First chat");
        await f.StartThreadAsync(member, room, "Second chat");
        return new Org(admin, owner, member, outsider, room, ownerThread);
    }

    private const string ChatTable = "mt_doc_conversationthread";
    private const string RoomTable = "mt_doc_room";

    /// <summary>The loader's answer, and (in <paramref name="reads"/>) every command it ran: what it read, not only what it returned.</summary>
    private async Task<(ProblemDetails Result, RoomDeleteAsk Ask, QueryCounter Reads)> DeleteLoadAsync(Guid room, Guid person)
    {
        var caller = await PersonAsync(person);
        var reads = new QueryCounter();
        await using var q = f.Query();
        q.Logger = reads;
        var (result, ask) = await DeleteRoomEndpoint.LoadAsync(room, caller, q, CancellationToken.None);
        return (result, ask, reads);
    }

    [Fact]
    public async Task a_refused_room_delete_reads_no_chats()
    {
        var org = await OrgAsync();

        var (member, memberAsk, memberReads) = await DeleteLoadAsync(org.Room, org.Member);
        var (outsider, outsiderAsk, outsiderReads) = await DeleteLoadAsync(org.Room, org.Outsider);

        member.Status.ShouldBe(403);
        outsider.Status.ShouldBe(404);
        foreach (var ask in new[] { memberAsk, outsiderAsk })
        {
            ask.Room.ShouldBeNull("a refusal is not handed the room");
            ask.Chats.ShouldBe(0, "a refusal is not counted any chats");
            ask.Asked.ShouldBeNull();
        }

        // What it read, not only what it holds: no command touched the chats before the gate decided.
        memberReads.Touched(RoomTable).ShouldBeTrue("the gate reads the room");
        memberReads.Touched(ChatTable).ShouldBeFalse("a refused member is not counted any chats");
        outsiderReads.Touched(RoomTable).ShouldBeTrue("the gate reads the room");
        outsiderReads.Touched(ChatTable).ShouldBeFalse("a refused outsider is not counted any chats");
        // And nothing else: a read that counts the chats some other way (another table, hand-written SQL) is one more command.
        memberReads.Commands.ShouldBe(2, "the earlier record, the room: nothing more for a refused member (the caller came in as a Person)");
        outsiderReads.Commands.ShouldBe(2, "the earlier record, the room: nothing more for a refused outsider");
        memberReads.StatementsTouching(PersonTable).ShouldBe(0, "the gate does not read the caller again");

        // Control: the owner is let through, with the room and its two chats counted.
        var (owner, ownerAsk, ownerReads) = await DeleteLoadAsync(org.Room, org.Owner);
        owner.ShouldBeSameAs(WolverineContinue.NoProblems);
        ownerReads.Touched(ChatTable).ShouldBeTrue("once allowed, the chats are counted");
        ownerReads.Commands.ShouldBe(3, "the gate's two reads, then the count of the chats");
        ownerAsk.Room.ShouldNotBeNull().Id.ShouldBe(org.Room);
        ownerAsk.Chats.ShouldBe(2);
        ownerAsk.Asked.ShouldBeNull();
    }

    [Fact]
    public async Task a_room_delete_asked_before_is_heard_by_its_asker_and_an_admin_and_the_room_gate_is_not_consulted()
    {
        var org = await OrgAsync();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            // The asker is only a member now: the room gate would answer 403 for them.
            s.Insert(new RoomDeletion { Id = org.Room, OrgId = (await f.OrgOfAsync(org.Admin)), RequestedBy = org.Member, RequestedAt = DateTimeOffset.UtcNow });
            await s.SaveChangesAsync();
        }

        var (asker, askerAsk, askerReads) = await DeleteLoadAsync(org.Room, org.Member);
        var (admin, adminAsk, adminReads) = await DeleteLoadAsync(org.Room, org.Admin);
        var (other, otherAsk, otherReads) = await DeleteLoadAsync(org.Room, org.Owner);

        asker.ShouldBeSameAs(WolverineContinue.NoProblems, "the person who asked");
        admin.ShouldBeSameAs(WolverineContinue.NoProblems, "an admin of the org");
        other.Status.ShouldBe(404, "not the asker and not an admin: 404, though they own the room");
        foreach (var reads in new[] { askerReads, adminReads, otherReads })
        {
            reads.Touched("mt_doc_roomdeletion").ShouldBeTrue("the earlier record is the gate's first read");
            reads.Touched(RoomTable).ShouldBeFalse("the room gate is not consulted, so the room is not read");
            reads.Touched(ChatTable).ShouldBeFalse();
            reads.Commands.ShouldBe(1, "the earlier record: nothing else");
        }
        foreach (var ask in new[] { askerAsk, adminAsk, otherAsk })
        {
            ask.Asked.ShouldNotBeNull().RequestedBy.ShouldBe(org.Member);
            ask.Room.ShouldBeNull("the room is not read once a delete was asked for");
            ask.Chats.ShouldBe(0);
        }
    }

    private const string PersonTable = "mt_doc_person";

    /// <summary>The commands the managed gate runs for any caller: the caller's person, then the room.</summary>
    private const int GateCommands = 2;

    /// <summary>The commands a converted managed gate runs: the room alone, since the caller came in as the middleware's Person.</summary>
    private const int ConvertedGateCommands = GateCommands - 1;

    /// <summary>The loader's answer for a hand-over to <paramref name="target"/>, and every command it ran.</summary>
    private async Task<(ProblemDetails Result, Room? Room, TransferTarget Target, QueryCounter Reads)> TransferLoadAsync(Guid room, Guid person, Guid target)
    {
        var caller = await PersonAsync(person);
        var reads = new QueryCounter();
        await using var q = f.Query();
        q.Logger = reads;
        var (result, loaded, found) = await TransferRoomEndpoint.LoadAsync(room, new TransferRoom(target), caller, q, CancellationToken.None);
        return (result, loaded, found, reads);
    }

    [Fact]
    public async Task a_refused_transfer_reads_no_target()
    {
        var org = await OrgAsync();

        // Both name the owner, a valid non-guest member of the room, as the target.
        var (member, memberRoom, memberTarget, memberReads) = await TransferLoadAsync(org.Room, org.Member, org.Owner);
        var (outsider, outsiderRoom, outsiderTarget, outsiderReads) = await TransferLoadAsync(org.Room, org.Outsider, org.Owner);

        member.Status.ShouldBe(403);
        outsider.Status.ShouldBe(404);
        foreach (var (who, room, target, reads) in new[]
                 {
                     (org.Member, memberRoom, memberTarget, memberReads),
                     (org.Outsider, outsiderRoom, outsiderTarget, outsiderReads),
                 })
        {
            room.ShouldBeNull("a refusal is not handed the room");
            target.ShouldBeSameAs(TransferTarget.None, "a refusal is handed no target");
            // What it read, not only what it holds: the gate read the room, and nothing looked up the target (nor the caller: it came in as a Person).
            reads.Bound(who).ShouldBeFalse($"the loader does not read the caller ({who}) again");
            reads.Touched(RoomTable).ShouldBeTrue("the gate reads the room");
            reads.Bound(org.Owner).ShouldBeFalse("the target is read only once the gate has allowed the caller");
            // Whatever its shape (by id, by a batch of ids, a query), an extra read is an extra command: the gate's own is one.
            reads.Commands.ShouldBe(ConvertedGateCommands, "the room: nothing read for the target");
            reads.StatementsTouching(PersonTable).ShouldBe(0, "no person is read for a refused caller");
        }

        // Control: the owner is let through, and the target is read (as a person) and holds its role.
        var (allowed, room2, target2, ownerReads) = await TransferLoadAsync(org.Room, org.Owner, org.Member);
        allowed.ShouldBeSameAs(WolverineContinue.NoProblems);
        room2.ShouldNotBeNull().Id.ShouldBe(org.Room);
        ownerReads.Bound(org.Member).ShouldBeTrue("once allowed, the target is read");
        ownerReads.Commands.ShouldBe(ConvertedGateCommands + 1, "the gate's read, and the target's");
        ownerReads.StatementsTouching(PersonTable).ShouldBe(1, "the target alone");
        target2.Roles.ShouldBe(new Dictionary<PersonId, OrgRole> { [new PersonId(org.Member)] = OrgRole.Member });
    }

    [Fact]
    public async Task a_transfer_target_who_is_missing_or_in_another_org_holds_no_role()
    {
        var org = await OrgAsync();
        var elsewhere = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new Person { Id = elsewhere, OrgId = Guid.NewGuid(), Role = OrgRole.Admin });
            await s.SaveChangesAsync();
        }

        var (missingResult, _, missing, _) = await TransferLoadAsync(org.Room, org.Owner, Guid.NewGuid());
        var (elsewhereResult, _, other, otherReads) = await TransferLoadAsync(org.Room, org.Owner, elsewhere);

        missingResult.ShouldBeSameAs(WolverineContinue.NoProblems, "the gate allowed the owner: only the target is empty");
        elsewhereResult.ShouldBeSameAs(WolverineContinue.NoProblems);
        missing.ShouldBeSameAs(TransferTarget.None, "no such person");
        otherReads.Bound(elsewhere).ShouldBeTrue("control: the person was read");
        other.ShouldBeSameAs(TransferTarget.None, "a person of another org has no role here");
    }

    /// <summary>The loader's answer for <paramref name="person"/> setting the room's people to <paramref name="people"/>, and every command it ran.</summary>
    private async Task<(ProblemDetails Result, Room? Room, Person Caller, OrgPeople Org, QueryCounter Reads)> PeopleLoadAsync(Guid room, Guid person, params Guid[] people)
    {
        var caller = await PersonAsync(person);
        var reads = new QueryCounter();
        await using var q = f.Query();
        q.Logger = reads;
        var (result, loaded, org) = await SetRoomPeopleEndpoint.LoadAsync(room, [.. people], caller, q, CancellationToken.None);
        return (result, loaded, caller, org, reads);
    }

    [Fact]
    public async Task org_people_are_read_only_when_an_admin_removes_the_owner()
    {
        var org = await OrgAsync();
        var everyone = new[] { org.Admin, org.Owner, org.Member, org.Outsider };

        // A refused caller, whose list takes the owner out (what would make the people be read, were they allowed). Each list
        // names someone who is neither the caller nor the room, so only a read of the asked people could bind them.
        var (member, memberRoom, memberCaller, memberOrg, memberReads) = await PeopleLoadAsync(org.Room, org.Member, org.Admin);
        var (outsider, outsiderRoom, outsiderCaller, outsiderOrg, outsiderReads) = await PeopleLoadAsync(org.Room, org.Outsider, org.Member);

        member.Status.ShouldBe(403);
        outsider.Status.ShouldBe(404);
        (await ProblemWire.WriteAsync(f, member)).Body.ShouldBe(ProblemBodies.Forbidden);
        (await ProblemWire.WriteAsync(f, outsider)).Body.ShouldBe(ProblemBodies.NotFound);
        foreach (var (who, asked, room, caller, read, reads) in new[]
                 {
                     (org.Member, org.Admin, memberRoom, memberCaller, memberOrg, memberReads),
                     (org.Outsider, org.Member, outsiderRoom, outsiderCaller, outsiderOrg, outsiderReads),
                 })
        {
            room.ShouldBeNull("a refusal is not handed the room");
            caller.Id.ShouldBe(who);
            read.ShouldBeSameAs(OrgPeople.None, "a refusal is handed no people");
            read.Ids.ShouldBeEmpty();
            read.People.ShouldBeNull();
            // What it read, not only what it holds: the gate's one read, the room, and no more (the caller came in as a Person).
            reads.Bound(who).ShouldBeFalse($"the loader does not read the caller ({who}) again");
            reads.Touched(RoomTable).ShouldBeTrue("the gate reads the room");
            reads.Commands.ShouldBe(ConvertedGateCommands, "the room: the org is not read for them");
            reads.StatementsTouching(PersonTable).ShouldBe(0, "no person is read for a refused caller");
            // And no read folded into the gate's own commands: the person asked for is not looked up.
            reads.Bound(asked).ShouldBeFalse("the people asked for are read only once the gate has allowed the caller");
        }

        // One allowed row per clause of the people read, each where that clause alone stops it:
        // the owner is the caller (leaving), the owner is not in the room (away), the list keeps the owner (keeping).

        // The owner's plain change: the ids are read (all four people of the org), the people are not.
        var (plain, _, _, plainOrg, plainReads) = await PeopleLoadAsync(org.Room, org.Owner, org.Owner, org.Member, org.Outsider);
        plain.ShouldBeSameAs(WolverineContinue.NoProblems);
        plainOrg.Ids.ShouldBe(everyone, ignoreOrder: true);
        plainOrg.People.ShouldBeNull();
        plainReads.Commands.ShouldBe(ConvertedGateCommands + 1, "the gate's read, and the ids");
        plainReads.StatementsTouching(PersonTable).ShouldBe(1, "the ids");

        // The owner taking themselves out is refused later (409), so the people are not read for them either.
        var (leaving, _, _, leavingOrg, leavingReads) = await PeopleLoadAsync(org.Room, org.Owner, org.Member);
        leaving.ShouldBeSameAs(WolverineContinue.NoProblems, "Validate, not the loader, refuses the owner leaving");
        leavingOrg.Ids.ShouldBe(everyone, ignoreOrder: true);
        leavingOrg.People.ShouldBeNull("the owner removing themselves is refused 409 before anyone is handed the room on");
        leavingReads.Commands.ShouldBe(ConvertedGateCommands + 1);
        leavingReads.StatementsTouching(PersonTable).ShouldBe(1);

        // An admin who is not the owner changing the list without taking the owner out: no people.
        var (keeping, _, _, keepingOrg, keepingReads) = await PeopleLoadAsync(org.Room, org.Admin, org.Owner, org.Member, org.Outsider);
        keeping.ShouldBeSameAs(WolverineContinue.NoProblems);
        keepingOrg.Ids.ShouldBe(everyone, ignoreOrder: true);
        keepingOrg.People.ShouldBeNull();
        keepingReads.Commands.ShouldBe(ConvertedGateCommands + 1);
        keepingReads.StatementsTouching(PersonTable).ShouldBe(1);

        // An owner who is not in the room (as a fallback owner who never joined): an admin's list cannot take them out, so
        // nobody is handed the room on, and the people are not read.
        var away = await f.CreateSharedRoomAsync(org.Owner, "Away room display name", [org.Owner, org.Member], ["jules"]);
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var seeded = (await s.LoadAsync<Room>(away)).ShouldNotBeNull();
            seeded.People = [org.Member];
            s.Store(seeded);
            await s.SaveChangesAsync();
        }
        var (outside, outsideRoom, _, outsideOrg, outsideReads) = await PeopleLoadAsync(away, org.Admin, org.Member);
        outside.ShouldBeSameAs(WolverineContinue.NoProblems);
        outsideRoom.ShouldNotBeNull().Owner.ShouldBe(org.Owner);
        outsideRoom.People.ShouldNotContain(org.Owner);
        outsideOrg.Ids.ShouldBe(everyone, ignoreOrder: true);
        outsideOrg.People.ShouldBeNull("an owner outside the room is not taken out by the list");
        outsideReads.Commands.ShouldBe(ConvertedGateCommands + 1);
        outsideReads.StatementsTouching(PersonTable).ShouldBe(1);

        // An admin who is not the owner taking the owner out: the org's people are read too, as one more query.
        var (removing, _, removingCaller, removingOrg, removingReads) = await PeopleLoadAsync(org.Room, org.Admin, org.Member);
        removing.ShouldBeSameAs(WolverineContinue.NoProblems);
        removingCaller.Id.ShouldBe(org.Admin);
        removingOrg.Ids.ShouldBe(everyone, ignoreOrder: true);
        removingOrg.People.ShouldNotBeNull().Select(p => p.Id).ShouldBe(everyone, ignoreOrder: true);
        removingOrg.People.ShouldAllBe(p => p.OrgId == removingCaller.OrgId);
        removingReads.Commands.ShouldBe(ConvertedGateCommands + 2, "the gate's read, the ids, and the people");
        removingReads.StatementsTouching(PersonTable).ShouldBe(2, "the ids, the people");
    }

    /// <summary>The member gate's answer for <paramref name="person"/> asking for <paramref name="room"/>, and every command it ran.</summary>
    private async Task<(IResult Result, Room? Room, Person Caller, QueryCounter Reads)> MemberLoadAsync(Guid room, Guid person)
    {
        var reads = new QueryCounter();
        await using var q = f.Query();
        q.Logger = reads;
        var (result, loaded, caller) = await q.MemberAsync(room, Principal(person), CancellationToken.None);
        return (result, loaded, caller, reads);
    }

    /// <summary>The chat member gate's answer for <paramref name="person"/> asking for <paramref name="thread"/>, and every command it ran.</summary>
    private async Task<(IResult Result, Room? Room, Person Caller, QueryCounter Reads)> ThreadMemberLoadAsync(Guid thread, Guid person)
    {
        var reads = new QueryCounter();
        await using var q = f.Query();
        q.Logger = reads;
        var (result, loaded, caller) = await q.MemberOfThreadAsync(thread, Principal(person), CancellationToken.None);
        return (result, loaded, caller, reads);
    }

    /// <summary>The commands the chat member gate runs for any caller who reaches the room: the caller, the chat, then the room.</summary>
    private const int ThreadGateCommands = 3;

    private const string ThreadTable = ChatTable;

    /// <summary>
    /// A person of another org, listed in the org's room straight in the store. No endpoint can do this (people are only added
    /// through org-checked lists, and a person's org never changes), so it pins the member gate's org clause on its own: it is
    /// in the room, the room is not gone, and only <c>room.OrgId == caller.OrgId</c> refuses them. A second org cannot be set up
    /// through the API (setup answers 409 once any org exists), so the person is stored as <c>a_transfer_target_who_is_...</c> does.
    /// </summary>
    private async Task<Guid> StrangerInTheRoomAsync(Org org)
    {
        var stranger = Guid.NewGuid();
        await using var s = f.Host.DocumentStore().LightweightSession();
        s.Store(new Person { Id = stranger, OrgId = Guid.NewGuid(), Role = OrgRole.Admin, DisplayName = "Stranger" });
        var room = (await s.LoadAsync<Room>(org.Room)).ShouldNotBeNull();
        room.People.Add(stranger);
        s.Store(room);
        await s.SaveChangesAsync();
        return stranger;
    }

    [Fact]
    public async Task the_room_member_gate_lets_a_member_in_with_the_room_and_refuses_anyone_else_with_an_empty_404()
    {
        var org = await OrgAsync();
        var gone = await f.CreateSharedRoomAsync(org.Owner, "Room being deleted", [org.Owner, org.Member], ["jules"]);
        var stranger = await StrangerInTheRoomAsync(org);
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var deleting = (await s.LoadAsync<Room>(gone)).ShouldNotBeNull();
            deleting.DeletingAt = DateTimeOffset.UtcNow;
            s.Store(deleting);
            await s.SaveChangesAsync();
        }

        // Refused: someone in the org but not in the room, a member of a room that is being deleted, a room that does not exist,
        // and someone of another org listed in the room (the org clause alone refuses them).
        var (outsider, outsiderRoom, outsiderCaller, outsiderReads) = await MemberLoadAsync(org.Room, org.Outsider);
        var (inGone, goneRoom, goneCaller, goneReads) = await MemberLoadAsync(gone, org.Member);
        var (missing, missingRoom, missingCaller, missingReads) = await MemberLoadAsync(Guid.NewGuid(), org.Member);
        var (elsewhere, elsewhereRoom, elsewhereCaller, elsewhereReads) = await MemberLoadAsync(org.Room, stranger);

        foreach (var (result, room, caller, who, reads) in new[]
                 {
                     (outsider, outsiderRoom, outsiderCaller, org.Outsider, outsiderReads),
                     (inGone, goneRoom, goneCaller, org.Member, goneReads),
                     (missing, missingRoom, missingCaller, org.Member, missingReads),
                     (elsewhere, elsewhereRoom, elsewhereCaller, stranger, elsewhereReads),
                 })
        {
            result.ShouldBeOfType<NotFound>("an empty 404, never a 403: a room the caller is not in is as good as absent");
            room.ShouldBeNull("a refusal is not handed the room");
            caller.Id.ShouldBe(who, "the caller is always the one loaded");
            reads.Bound(who).ShouldBeTrue("the gate reads the caller");
            reads.Touched(RoomTable).ShouldBeTrue("the gate reads the room");
            reads.Commands.ShouldBe(GateCommands, "the caller, then the room: nothing else is read for them");
            reads.StatementsTouching(PersonTable).ShouldBe(1, "only the caller is read as a person");
            reads.Touched(ChatTable).ShouldBeFalse();
            // The room's owner and its other member are not the caller: only a read of them would bind them.
            foreach (var other in new[] { org.Owner, org.Admin }.Where(p => p != who)) reads.Bound(other).ShouldBeFalse("nobody but the caller is read");
        }

        // A member: let through with the room asked for, and no read beyond the gate's own.
        var (member, loaded, memberCaller, memberReads) = await MemberLoadAsync(org.Room, org.Member);
        (member is WolverineContinue).ShouldBeTrue();
        loaded.ShouldNotBeNull().Id.ShouldBe(org.Room);
        memberCaller.Id.ShouldBe(org.Member);
        memberReads.Commands.ShouldBe(GateCommands);
    }

    [Fact]
    public async Task the_chat_member_gate_hands_a_member_the_chats_own_room_and_refuses_anyone_else_with_an_empty_404()
    {
        var org = await OrgAsync();
        // A second room that has only the owner in it, with a chat the owner started there.
        var other = await f.CreateSharedRoomAsync(org.Owner, "Other room display name", [org.Owner], ["jules"]);
        var otherThread = await f.StartThreadAsync(org.Owner, other, "Other chat");
        var closed = await f.StartThreadAsync(org.Owner, org.Room, "Closed chat");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var stream = await s.Events.FetchForExclusiveWriting<ConversationThread>(closed);
            ThreadCloser.Close(stream, org.Owner, DateTimeOffset.UtcNow).ShouldBeTrue();
            await s.SaveChangesAsync();
        }

        var stranger = await StrangerInTheRoomAsync(org);

        // Refused: an outsider asking for the owner's chat; a member asking for a chat of a room they are not in; someone of
        // another org listed in the chat's room (the org clause alone refuses them); a closed chat; a chat that does not exist.
        var (outsider, outsiderRoom, outsiderCaller, outsiderReads) = await ThreadMemberLoadAsync(org.OwnerThread, org.Outsider);
        var (notInRoom, notInRoomRoom, notInRoomCaller, notInRoomReads) = await ThreadMemberLoadAsync(otherThread, org.Member);
        var (elsewhere, elsewhereRoom, elsewhereCaller, elsewhereReads) = await ThreadMemberLoadAsync(org.OwnerThread, stranger);
        var (inClosed, closedRoom, closedCaller, closedReads) = await ThreadMemberLoadAsync(closed, org.Member);
        var (missing, missingRoom, missingCaller, missingReads) = await ThreadMemberLoadAsync(Guid.NewGuid(), org.Member);

        foreach (var (result, room, caller, who, reads, roomRead) in new[]
                 {
                     (outsider, outsiderRoom, outsiderCaller, org.Outsider, outsiderReads, true),
                     (notInRoom, notInRoomRoom, notInRoomCaller, org.Member, notInRoomReads, true),
                     (elsewhere, elsewhereRoom, elsewhereCaller, stranger, elsewhereReads, true),
                     // A chat that is closed, or absent, answers before its room is looked at.
                     (inClosed, closedRoom, closedCaller, org.Member, closedReads, false),
                     (missing, missingRoom, missingCaller, org.Member, missingReads, false),
                 })
        {
            result.ShouldBeOfType<NotFound>("an empty 404, never a 403");
            room.ShouldBeNull("a refusal is not handed the room");
            caller.Id.ShouldBe(who, "the caller is always the one loaded");
            reads.Bound(who).ShouldBeTrue("the gate reads the caller");
            reads.Touched(ThreadTable).ShouldBeTrue("the gate reads the chat");
            reads.Touched(RoomTable).ShouldBe(roomRead);
            reads.Commands.ShouldBe(roomRead ? ThreadGateCommands : GateCommands, "the caller, the chat and (once it is open) its room: nothing else");
            reads.StatementsTouching(PersonTable).ShouldBe(1, "only the caller is read as a person");
            // The chat's starter (the owner) is read by nothing here: only a read of the chat's people could bind them.
            if (who != org.Owner) reads.Bound(org.Owner).ShouldBeFalse("the chat's starter is not read for a refused caller");
        }

        // A member of the chat's room: let through with that chat's own room, whichever chat it is.
        var (member, loaded, memberCaller, memberReads) = await ThreadMemberLoadAsync(org.OwnerThread, org.Member);
        (member is WolverineContinue).ShouldBeTrue();
        loaded.ShouldNotBeNull().Id.ShouldBe(org.Room);
        memberCaller.Id.ShouldBe(org.Member);
        memberReads.Commands.ShouldBe(ThreadGateCommands);
        // The owner is in both rooms: each chat answers with its own room.
        var (ownerHere, hereRoom, _, _) = await ThreadMemberLoadAsync(org.OwnerThread, org.Owner);
        var (ownerThere, thereRoom, _, _) = await ThreadMemberLoadAsync(otherThread, org.Owner);
        (ownerHere is WolverineContinue).ShouldBeTrue();
        (ownerThere is WolverineContinue).ShouldBeTrue();
        hereRoom.ShouldNotBeNull().Id.ShouldBe(org.Room);
        thereRoom.ShouldNotBeNull().Id.ShouldBe(other);
    }

    /// <summary>
    /// The running-turns read is gated by the chat member gate and reads nothing of its own in its loader: its turns are read by
    /// the endpoint, after a continue, from the chat the gate hands on (it is not read again). A caller who is refused costs the chat
    /// and the room, and no turn; the caller is the caller middleware's, so no person is read here.
    /// </summary>
    [Fact]
    public async Task a_refused_running_turns_read_touches_no_turn()
    {
        var org = await OrgAsync();

        async Task<(ProblemDetails Result, ConversationThread? Thread, Room? Room, QueryCounter Reads)> LoadAsync(Guid person)
        {
            var caller = await PersonAsync(person);
            var reads = new QueryCounter();
            await using var q = f.Query();
            q.Logger = reads;
            var (result, thread, room) = await ListRunningTurnsEndpoint.LoadAsync(org.OwnerThread, caller, q, CancellationToken.None);
            return (result, thread, room, reads);
        }

        var (outsider, outsiderThread, outsiderRoom, outsiderReads) = await LoadAsync(org.Outsider);
        var (member, memberThread, memberRoom, memberReads) = await LoadAsync(org.Member);

        outsider.Status.ShouldBe(404, "a 404, never a 403");
        (await ProblemWire.WriteAsync(f, outsider)).Body.ShouldBe(ProblemBodies.NotFound);
        outsiderThread.ShouldBeNull("a refusal is not handed the chat");
        outsiderRoom.ShouldBeNull("a refusal is not handed the room");
        outsiderReads.Commands.ShouldBe(ThreadGateCommands - 1, "the chat and its room: nothing else (the caller came in as a Person)");
        outsiderReads.StatementsTouching(PersonTable).ShouldBe(0);
        outsiderReads.Touched(ChatTable).ShouldBeTrue("the gate reads the chat");
        outsiderReads.Touched(TurnTable).ShouldBeFalse("a refused outsider is not read the chat's turns");
        // Allowed: the same gate, handed the chat and its own room (the turns follow in the endpoint, which the host tests cover).
        member.ShouldBeSameAs(WolverineContinue.NoProblems);
        memberThread.ShouldNotBeNull().Id.ShouldBe(org.OwnerThread);
        memberRoom.ShouldNotBeNull().Id.ShouldBe(org.Room);
        memberReads.Commands.ShouldBe(ThreadGateCommands - 1);
        memberReads.Touched(TurnTable).ShouldBeFalse("the loader reads no turn: the endpoint does, once the gate has let it in");
    }

    /// <summary>
    /// The file fetch's loader asks the member gate first, and only then the file store. The store checks the room too, so on the wire a
    /// caller the route's own gate let through by mistake would still be told 404: what shows the route's gate is its own is that a
    /// refused caller costs the chat and the room, and nothing of the org or the file. A closed chat costs the chat alone.
    /// </summary>
    [Fact]
    public async Task a_refused_file_fetch_reads_neither_the_org_nor_the_file()
    {
        var org = await OrgAsync();
        var file = await f.SeedFileAsync(org.OwnerThread, $"room:{org.Room}");
        var closed = await f.StartThreadAsync(org.Owner, org.Room, "Closed chat");
        var closedFile = await f.SeedFileAsync(closed, $"room:{org.Room}");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var stream = await s.Events.FetchForExclusiveWriting<ConversationThread>(closed);
            ThreadCloser.Close(stream, org.Owner, DateTimeOffset.UtcNow).ShouldBeTrue();
            await s.SaveChangesAsync();
        }

        async Task<(ProblemDetails Result, Meshstead.Artifacts.ChatArtifact? File, QueryCounter Reads)> LoadAsync(Guid thread, string id, Guid person)
        {
            var caller = await PersonAsync(person);
            var reads = new QueryCounter();
            await using var q = f.Query();
            q.Logger = reads;
            var (result, artifact) = await FetchArtifactEndpoint.LoadAsync(thread, id, caller, q, new Meshstead.Artifacts.ChatArtifactStore(q),
                new MartenOrgSnapshotSource(q), CancellationToken.None);
            return (result, artifact, reads);
        }

        foreach (var (name, thread, id, person, commands) in new[]
                 {
                     ("someone in the org, not in the room", org.OwnerThread, file, org.Outsider, ThreadGateCommands - 1),
                     ("an admin, not in the room", org.OwnerThread, file, org.Admin, ThreadGateCommands - 1),
                     ("a member, of a closed chat", closed, closedFile, org.Member, 1),
                 })
        {
            var (result, artifact, reads) = await LoadAsync(thread, id, person);
            result.Status.ShouldBe(404, name);
            artifact.ShouldBeNull(name);
            reads.Commands.ShouldBe(commands, $"{name}: the gate's reads, and nothing of the org or the file");
            reads.Touched(ArtifactTable).ShouldBeFalse($"{name}: the file is not looked up");
            reads.StatementsTouching(PersonTable).ShouldBe(0, $"{name}: the org's people are not read");
        }

        // Control: a member of an open chat is let in with the file, and the store's reads follow the gate's.
        var (allowed, served, allowedReads) = await LoadAsync(org.OwnerThread, file, org.Member);
        allowed.ShouldBeSameAs(WolverineContinue.NoProblems);
        served.ShouldNotBeNull().Id.ShouldBe(file);
        allowedReads.Touched(ArtifactTable).ShouldBeTrue("control: the file is looked up once the gate allows");
        allowedReads.Commands.ShouldBeGreaterThan(ThreadGateCommands - 1);
    }

    private const string ArtifactTable = "mt_doc_chatartifact";

    /// <summary>The chat delete loader's answer for <paramref name="person"/> asking to delete <paramref name="thread"/>, and every command it ran.</summary>
    private async Task<(ProblemDetails Result, ThreadDeleteAsk Ask, QueryCounter Reads)> ThreadDeleteLoadAsync(Guid thread, Guid person)
    {
        var caller = await PersonAsync(person);
        var reads = new QueryCounter();
        await using var q = f.Query();
        q.Logger = reads;
        var (result, ask) = await DeleteThreadEndpoint.LoadAsync(thread, caller, q, CancellationToken.None);
        return (result, ask, reads);
    }

    private const string EventsTable = "mt_events";
    private const string MessageTable = "mt_doc_messagerecord";
    private const string TurnTable = "mt_doc_turnrecord";
    private const string DeletionTable = "mt_doc_threaddeletion";

    /// <summary>
    /// An earlier delete's record, the chat and its room (the caller came in as the middleware's Person): what the chat delete's gate
    /// reads for any caller who gets as far as the room. The chat's starter is read after those (<see cref="ThreadStarter.OfAsync"/>: from the chat's first event, for a
    /// snapshot that predates it), and only to decide between continuing and a 403.
    /// </summary>
    private const int ThreadDeleteGateCommands = 3;

    [Fact]
    public async Task a_refused_chat_delete_reads_the_starter_only_when_it_has_to_say_403()
    {
        var org = await OrgAsync();
        // The snapshots as an older version stored them, with no StartedBy: the starter is then read from the chat's first event, a read
        // that shows in the commands (a snapshot that has it needs none).
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var old = (await s.LoadAsync<ConversationThread>(org.OwnerThread)).ShouldNotBeNull();
            old.StartedBy = null;
            s.Store(old);
            await s.SaveChangesAsync();
        }
        var stranger = await StrangerInTheRoomAsync(org);
        var closed = await f.StartThreadAsync(org.Owner, org.Room, "Closed chat");
        var deleting = await f.CreateSharedRoomAsync(org.Owner, "Room being deleted", [org.Owner, org.Member], ["jules"]);
        var deletingThread = await f.StartThreadAsync(org.Owner, deleting, "Chat in a room being deleted");
        var mine = await f.PrivateRoomAsync(org.Owner);
        var privateThread = await f.StartThreadAsync(org.Owner, mine, "Private chat");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var stream = await s.Events.FetchForExclusiveWriting<ConversationThread>(closed);
            ThreadCloser.Close(stream, org.Owner, DateTimeOffset.UtcNow).ShouldBeTrue();
            var room = (await s.LoadAsync<Room>(deleting)).ShouldNotBeNull();
            room.DeletingAt = DateTimeOffset.UtcNow;
            s.Store(room);
            await s.SaveChangesAsync();
        }

        // One row for each clause that alone refuses before the starter is read: someone not in the room and not a shared room's admin;
        // someone of another org in the room; a room being deleted; a private room an admin is not in; a closed chat; an absent one.
        var (outsider, outsiderAsk, outsiderReads) = await ThreadDeleteLoadAsync(org.OwnerThread, org.Outsider);
        var (elsewhere, elsewhereAsk, elsewhereReads) = await ThreadDeleteLoadAsync(org.OwnerThread, stranger);
        var (inDeleting, deletingAsk, deletingReads) = await ThreadDeleteLoadAsync(deletingThread, org.Member);
        var (adminPrivate, privateAsk, privateReads) = await ThreadDeleteLoadAsync(privateThread, org.Admin);
        var (inClosed, closedAsk, closedReads) = await ThreadDeleteLoadAsync(closed, org.Owner);
        var (missing, missingAsk, missingReads) = await ThreadDeleteLoadAsync(Guid.NewGuid(), org.Owner);

        foreach (var (result, ask, who, reads, roomRead) in new[]
                 {
                     (outsider, outsiderAsk, org.Outsider, outsiderReads, true),
                     (elsewhere, elsewhereAsk, stranger, elsewhereReads, true),
                     (inDeleting, deletingAsk, org.Member, deletingReads, true),
                     (adminPrivate, privateAsk, org.Admin, privateReads, true),
                     // A chat that is closed, or absent, answers before its room is looked at.
                     (inClosed, closedAsk, org.Owner, closedReads, false),
                     (missing, missingAsk, org.Owner, missingReads, false),
                 })
        {
            result.Status.ShouldBe(404, "a 404, never a 403");
            ask.Asked.ShouldBeNull();
            if (roomRead) ask.Room.ShouldNotBeNull("the room had been read when it refused");
            else ask.Room.ShouldBeNull("it refused before the room was read");
            reads.Bound(who).ShouldBeFalse("the gate does not read the caller: it came in as a Person");
            reads.Touched(DeletionTable).ShouldBeTrue("an earlier record is the gate's first read");
            reads.Touched(ThreadTable).ShouldBeTrue("the gate reads the chat");
            reads.Touched(RoomTable).ShouldBe(roomRead);
            reads.Commands.ShouldBe(roomRead ? ThreadDeleteGateCommands : ThreadDeleteGateCommands - 1, "the record, the chat and (once it is open) its room: nothing else");
            reads.StatementsTouching(PersonTable).ShouldBe(0, "no person is read");
            reads.Touched(EventsTable).ShouldBeFalse("the starter is not read for someone who is refused before the 403");
            reads.Touched(MessageTable).ShouldBeFalse("nothing is counted for a refused caller");
            reads.Touched(TurnTable).ShouldBeFalse("nothing is counted for a refused caller");
            // The chat's starter is not the caller: only a read of the starter as a person would bind them.
            if (who != org.Owner) reads.Bound(org.Owner).ShouldBeFalse("the chat's starter is not read as a person");
        }

        // A member of the room who may not delete this chat: the starter is read to decide, so the 403 is the one refusal that reads it.
        var (member, memberAsk, memberReads) = await ThreadDeleteLoadAsync(org.OwnerThread, org.Member);
        member.Status.ShouldBe(403);
        memberAsk.Asked.ShouldBeNull();
        memberAsk.Room.ShouldNotBeNull().Id.ShouldBe(org.Room);
        memberReads.Touched(EventsTable).ShouldBeTrue("the starter is read from the chat's first event");
        memberReads.Commands.ShouldBe(ThreadDeleteGateCommands + 1);
        memberReads.Touched(MessageTable).ShouldBeFalse();
        memberReads.Touched(TurnTable).ShouldBeFalse();

        // Controls: the owner, and an admin who is not in the room, are let through with the room and the same reads.
        foreach (var who in new[] { org.Owner, org.Admin })
        {
            var (allowed, ask, reads) = await ThreadDeleteLoadAsync(org.OwnerThread, who);
            allowed.ShouldBeSameAs(WolverineContinue.NoProblems);
            ask.Asked.ShouldBeNull();
            ask.Room.ShouldNotBeNull().Id.ShouldBe(org.Room);
            reads.Touched(EventsTable).ShouldBeTrue("once the room is passed, the starter is read");
            reads.Commands.ShouldBe(ThreadDeleteGateCommands + 1);
            reads.Touched(MessageTable).ShouldBeFalse("the counts are the endpoint method's, not the loader's");
        }
    }

    [Fact]
    public async Task a_chat_delete_asked_before_is_heard_by_its_asker_and_an_admin_and_nothing_else_is_read()
    {
        var org = await OrgAsync();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            // The asker is only a member now: the chat gate would answer 403 for them.
            s.Insert(new ThreadDeletion { Id = org.OwnerThread, OrgId = await f.OrgOfAsync(org.Admin), RoomId = org.Room, RequestedBy = org.Member, RequestedAt = DateTimeOffset.UtcNow });
            await s.SaveChangesAsync();
        }

        var (asker, askerAsk, askerReads) = await ThreadDeleteLoadAsync(org.OwnerThread, org.Member);
        var (admin, adminAsk, adminReads) = await ThreadDeleteLoadAsync(org.OwnerThread, org.Admin);
        var (other, otherAsk, otherReads) = await ThreadDeleteLoadAsync(org.OwnerThread, org.Owner);

        asker.ShouldBeSameAs(WolverineContinue.NoProblems, "the person who asked");
        admin.ShouldBeSameAs(WolverineContinue.NoProblems, "an admin of the org");
        other.Status.ShouldBe(404, "not the asker and not an admin: 404, though they own the room and started the chat");
        foreach (var reads in new[] { askerReads, adminReads, otherReads })
        {
            reads.Touched(DeletionTable).ShouldBeTrue("the earlier record is the gate's first read");
            reads.Touched(ThreadTable).ShouldBeFalse("the chat gate is not consulted");
            reads.Touched(RoomTable).ShouldBeFalse("so the room is not read either");
            reads.Commands.ShouldBe(1, "the record alone");
        }
        foreach (var ask in new[] { askerAsk, adminAsk, otherAsk })
        {
            ask.Asked.ShouldNotBeNull().RequestedBy.ShouldBe(org.Member);
            ask.Room.ShouldBeNull("the room is not read once a delete was asked for");
        }
    }

    /// <summary>The admin chat list's gate answer for <paramref name="person"/> asking for <paramref name="room"/>, and every command it ran.</summary>
    private async Task<(ProblemDetails Result, Room? Room, QueryCounter Reads)> AdminListLoadAsync(Guid room, Guid person)
    {
        var caller = await PersonAsync(person);
        var reads = new QueryCounter();
        await using var q = f.Query();
        q.Logger = reads;
        var (result, loaded) = await AdminRoomThreadsEndpoint.LoadAsync(room, caller, q, CancellationToken.None);
        return (result, loaded, reads);
    }

    [Fact]
    public async Task the_admin_chat_list_gate_reads_only_the_room_and_refuses_with_the_fixed_404()
    {
        var org = await OrgAsync();
        var mine = await f.PrivateRoomAsync(org.Owner);
        var privateThread = await f.StartThreadAsync(org.Owner, mine, "Private chat");
        var deleting = await f.CreateSharedRoomAsync(org.Owner, "Room being deleted", [org.Owner, org.Member], ["jules"]);
        var deletingThread = await f.StartThreadAsync(org.Owner, deleting, "Chat in a room being deleted");
        var elsewhere = await f.CreateSharedRoomAsync(org.Owner, "Room of another org", [org.Owner, org.Member], ["jules"]);
        var elsewhereThread = await f.StartThreadAsync(org.Owner, elsewhere, "Chat in a room of another org");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var going = (await s.LoadAsync<Room>(deleting)).ShouldNotBeNull();
            going.DeletingAt = DateTimeOffset.UtcNow;
            s.Store(going);
            var theirs = (await s.LoadAsync<Room>(elsewhere)).ShouldNotBeNull();
            theirs.OrgId = Guid.NewGuid();
            s.Store(theirs);
            await s.SaveChangesAsync();
        }

        // One row for each clause that alone refuses an admin who is in none of these rooms: no such room, a private room,
        // a room being deleted, a room of another org.
        var rows = new[]
        {
            (Name: "no such room", Result: await AdminListLoadAsync(Guid.NewGuid(), org.Admin), Chat: (Guid?)null),
            (Name: "a private room", Result: await AdminListLoadAsync(mine, org.Admin), Chat: privateThread),
            (Name: "a room being deleted", Result: await AdminListLoadAsync(deleting, org.Admin), Chat: deletingThread),
            (Name: "a room of another org", Result: await AdminListLoadAsync(elsewhere, org.Admin), Chat: elsewhereThread),
        };
        foreach (var (name, (result, room, reads), chat) in rows)
        {
            result.Status.ShouldBe(404, $"{name}: a 404, never a 403");
            room.ShouldBeNull($"{name}: a refusal is not handed the room");
            reads.Commands.ShouldBe(ConvertedGateCommands, $"{name}: the room, nothing else (the caller came in as a Person)");
            reads.StatementsTouching(PersonTable).ShouldBe(0, name);
            reads.StatementsTouching(RoomTable).ShouldBe(1, name);
            reads.Touched(ChatTable).ShouldBeFalse($"{name}: the room's chats are not listed for a refused caller");
            reads.Touched(MessageTable).ShouldBeFalse($"{name}: nothing is counted for a refused caller");
            if (chat is { } thread) reads.Bound(thread).ShouldBeFalse($"{name}: only a read of the chats would bind one");
        }

        // An admin who is neither the owner nor in the room is let in with the room: the not-found clause is the only way out.
        var (allowed, room2, _) = await AdminListLoadAsync(org.Room, org.Admin);
        allowed.ShouldBeSameAs(WolverineContinue.NoProblems);
        room2.ShouldNotBeNull().Id.ShouldBe(org.Room);
        room2.People.ShouldNotContain(org.Admin);
        room2.Owner.ShouldNotBe(org.Admin);
    }

    [Fact]
    public async Task the_admin_chat_list_counts_every_chat_in_one_query_and_reads_a_starter_only_for_an_old_snapshot()
    {
        var org = await OrgAsync();
        var third = await f.StartThreadAsync(org.Member, org.Room, "Third chat");
        await f.SeedMessageAsync(org.OwnerThread, org.Owner, "one");
        await f.SeedMessageAsync(org.OwnerThread, org.Owner, "two");
        await f.SeedMessageAsync(third, org.Member, "three");
        // The owner's snapshot as an older version stored it, with no StartedBy: only its starter is read from the stream.
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var old = (await s.LoadAsync<ConversationThread>(org.OwnerThread)).ShouldNotBeNull();
            old.StartedBy = null;
            s.Store(old);
            await s.SaveChangesAsync();
        }

        var reads = new QueryCounter();
        await using var q = f.Query();
        q.Logger = reads;
        var room = (await q.LoadAsync<Room>(org.Room)).ShouldNotBeNull();
        var before = reads.Commands;
        var rows = await AdminRoomThreadsEndpoint.Get(room, q, new MartenConversationReader(q), CancellationToken.None);

        rows.Count.ShouldBe(3);
        rows.Single(r => r.Id == org.OwnerThread).ShouldSatisfyAllConditions(r => r.Messages.ShouldBe(2), r => r.StartedBy.ShouldBe(org.Owner));
        rows.Single(r => r.Id == third).ShouldSatisfyAllConditions(r => r.Messages.ShouldBe(1), r => r.StartedBy.ShouldBe(org.Member));
        rows.Where(r => r.Id != org.OwnerThread && r.Id != third).ShouldHaveSingleItem().Messages.ShouldBe(0);
        // The chats, one count for all three, and the one starter that the snapshot did not hold.
        (reads.Commands - before).ShouldBe(3);
        reads.StatementsTouching(ChatTable).ShouldBe(1);
        reads.StatementsTouching(MessageTable).ShouldBe(1, "one count for every chat, not one each");
        reads.StatementsTouching(EventsTable).ShouldBe(1, "a starter is read from the stream only for the snapshot that has none");
    }

    // ---- the skill acts: the loaders of Share, Undo and Delete ----

    private const string SkillTable = "mt_doc_skill";
    private const string SkillVersionTable = "mt_doc_skillversion";

    /// <summary>The org snapshot's commands: the org, its people, its rooms. Every skill gate that goes past the skill runs them.</summary>
    private const int SnapshotCommands = 3;

    private static SkillWrite SkillWrittenBy(SkillWorld w, Guid room, Guid person) =>
        new(SkillTestData.Use(w.Org, SkillWorld.Agent, room, person), SkillAuthor.Agent, new PersonId(person), new ThreadId(Guid.NewGuid()),
            new TurnId(Guid.NewGuid()), "call_1", [], ReadPrivate: false);

    private async Task<T> WithSkillStoreAsync<T>(Func<SkillStore, Task<T>> act)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        return await act(scope.ServiceProvider.GetRequiredService<SkillStore>());
    }

    // The loaders take the caller the caller middleware loaded (read here, outside the counted session, as the middleware reads it
    // before the loader runs), so what is counted is the loader's own reads alone.

    private async Task<(ProblemDetails Result, SkillActTarget Target, SkillActReads Loaded, QueryCounter Reads)> ShareLoadAsync(Guid skill, Guid person)
    {
        var caller = await PersonAsync(person);
        var reads = new QueryCounter();
        await using var q = f.Query();
        q.Logger = reads;
        var (result, target, loaded) = await ShareSkillEndpoint.LoadAsync(skill, caller, q, CancellationToken.None);
        return (result, target, loaded, reads);
    }

    private async Task<(ProblemDetails Result, SkillActTarget Target, SkillActReads Loaded, QueryCounter Reads)> UndoLoadAsync(Guid change, Guid person)
    {
        var caller = await PersonAsync(person);
        var reads = new QueryCounter();
        await using var q = f.Query();
        q.Logger = reads;
        var (result, target, loaded) = await UndoSkillChangeEndpoint.LoadAsync(change, caller, q, CancellationToken.None);
        return (result, target, loaded, reads);
    }

    private async Task<(ProblemDetails Result, SkillActTarget Target, QueryCounter Reads)> EraseLoadAsync(Guid skill, Guid person)
    {
        var caller = await PersonAsync(person);
        var reads = new QueryCounter();
        await using var q = f.Query();
        q.Logger = reads;
        var (result, target) = await DeleteSkillEndpoint.LoadAsync(skill, caller, q, CancellationToken.None);
        return (result, target, reads);
    }

    /// <summary>A skill loader's refusal: a new problem (never the shared continue) with the status, and on the wire the fixed body for it.</summary>
    private async Task ShouldRefuseAsync(ProblemDetails problem, int status, string because)
    {
        problem.ShouldNotBeSameAs(WolverineContinue.NoProblems, because);
        problem.Status.ShouldBe(status, because);
        var wire = await ProblemWire.WriteAsync(f, problem);
        (wire.Status, wire.ContentType).ShouldBe((status, ProblemBodies.ContentType), because);
        wire.Body.ShouldBe(ProblemBodies.For(status), because + ": the fixed RFC body, nothing about the skill");
    }

    [Fact]
    public async Task a_refused_share_is_read_nothing_beyond_the_skill_the_org_and_the_room()
    {
        var w = await f.SkillWorldAsync();
        // The room's skill (the shared room is the admin's), and the agent's own skill of that name already there.
        var source = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, SkillTestData.ReachOf(w.Shared), "deploy-checks", "1. Build.");
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "deploy-checks", "1. Old.");
        const string ownKey = "agent|deploy-checks";

        var (member, memberTarget, memberLoaded, memberReads) = await ShareLoadAsync(source.Id, w.MemberA);
        var (outsider, outsiderTarget, outsiderLoaded, outsiderReads) = await ShareLoadAsync(source.Id, w.Guest);

        await ShouldRefuseAsync(member, 403, "a member who may see the room's skill and not share it");
        await ShouldRefuseAsync(outsider, 404, "a guest the room's skill is hidden from");
        foreach (var (target, loaded, reads) in new[] { (memberTarget, memberLoaded, memberReads), (outsiderTarget, outsiderLoaded, outsiderReads) })
        {
            target.ShouldBe(SkillActTarget.None, "a refusal is handed nothing");
            loaded.ShouldBe(SkillActReads.None, "a refusal is handed nothing");
            reads.Touched(SkillTable).ShouldBeTrue("the gate reads the skill");
            reads.Touched(SkillVersionTable).ShouldBeFalse("a refusal is not read any version");
            reads.Bound(ownKey).ShouldBeFalse("a refusal is not read the agent's own skill of that name");
        }
        memberReads.Commands.ShouldBe(1 + SnapshotCommands + 1, "the skill, the org's, the room (the caller is the middleware's)");
        outsiderReads.Commands.ShouldBe(1 + SnapshotCommands, "the skill, the org's: a skill that cannot be seen is not read further");

        // Control: the room's owner is let through, and then the current version and the agent's own skill are read.
        var (owner, ownerTarget, ownerLoaded, ownerReads) = await ShareLoadAsync(source.Id, w.Admin);
        owner.ShouldBeSameAs(WolverineContinue.NoProblems);
        ownerTarget.Skill.ShouldNotBeNull().Id.ShouldBe(source.Id);
        ownerTarget.Room.ShouldNotBeNull().Id.ShouldBe(w.Shared);
        ownerLoaded.Current.ShouldNotBeNull().SkillId.ShouldBe(source.Id);
        ownerLoaded.Holder.ShouldNotBeNull().Reach.ShouldBe("agent");
        ownerReads.Bound(ownKey).ShouldBeTrue("once allowed, the agent's own skill of that name is looked up");
        ownerLoaded.HolderCurrent.ShouldNotBeNull().SkillId.ShouldBe(ownerLoaded.Holder.Id);
        ownerReads.StatementsTouching(SkillVersionTable).ShouldBe(2, "once allowed, the version the person was shown and the agent's own skill's are read");
        ownerReads.Commands.ShouldBe(1 + SnapshotCommands + 1 + 3,
            "the gate's reads, then the version, the agent's own skill and its version (no count: it exists)");
    }

    [Fact]
    public async Task a_refused_undo_is_read_the_change_its_skill_the_org_and_the_room_and_no_other_version()
    {
        var w = await f.SkillWorldAsync();
        var write = SkillWrittenBy(w, w.Shared, w.MemberA);
        // A room's skill renamed once: undoing the rename reads the version before it, and the skill that holds the name it had.
        var created = (await WithSkillStoreAsync(s => s.CreateAsync(write, "old-name", "Steps", "1. Build.", CancellationToken.None))).Skill!;
        var rename = (await WithSkillStoreAsync(s => s.PatchAsync(write, "old-name", null, null, null, null, "new-name", CancellationToken.None))).ChangeId!.Value;
        var oldKey = $"{SkillTestData.ReachOf(w.Shared)}|old-name";
        // And an agent's own skill, which only an admin or its sharer may undo.
        var agents = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "shared-steps", "1. Ship.");
        var agentsChange = (await f.AllSkillVersionsAsync(agents.Id)).Single().Id;

        var (member, memberTarget, memberLoaded, memberReads) = await UndoLoadAsync(agentsChange, w.MemberA);
        var (outsider, outsiderTarget, outsiderLoaded, outsiderReads) = await UndoLoadAsync(rename, w.Guest);

        await ShouldRefuseAsync(member, 403, "a member who may see the agent's own skill and not undo its change");
        await ShouldRefuseAsync(outsider, 404, "a guest the room's skill is hidden from");
        foreach (var (target, loaded, reads) in new[] { (memberTarget, memberLoaded, memberReads), (outsiderTarget, outsiderLoaded, outsiderReads) })
        {
            target.ShouldBe(SkillActTarget.None, "a refusal is handed nothing");
            loaded.ShouldBe(SkillActReads.None, "a refusal is handed nothing");
            reads.Touched(SkillTable).ShouldBeTrue("the gate reads the skill");
            reads.StatementsTouching(SkillVersionTable).ShouldBe(1, "the change itself is the only version a refusal is read");
            reads.Bound(oldKey).ShouldBeFalse("a refusal is not read the skill that holds the earlier name");
        }
        memberReads.Commands.ShouldBe(2 + SnapshotCommands, "the change, its skill and the org's (the agent's own has no room; the caller is the middleware's)");
        outsiderReads.Commands.ShouldBe(2 + SnapshotCommands, "the change, its skill and the org's: a skill that cannot be seen is not read further");

        // Control: a person of the room is let through, and then the version before and the holder of the earlier name are read.
        var (allowed, target2, loaded2, reads2) = await UndoLoadAsync(rename, w.MemberA);
        allowed.ShouldBeSameAs(WolverineContinue.NoProblems);
        target2.Change.ShouldNotBeNull().Id.ShouldBe(rename);
        target2.Skill.ShouldNotBeNull().Id.ShouldBe(created.Id);
        loaded2.Previous.ShouldNotBeNull().Number.ShouldBe(1);
        loaded2.Holder.ShouldBeNull("nothing holds the earlier name now");
        reads2.Bound(oldKey).ShouldBeTrue("once allowed, the skill that holds the earlier name is looked up");
        reads2.StatementsTouching(SkillVersionTable).ShouldBe(2, "the change, then the version before it");
        reads2.Commands.ShouldBe(2 + SnapshotCommands + 1 + 2, "the gate's reads, then the version before and the holder of the name");
    }

    [Fact]
    public async Task a_refused_delete_reads_the_skill_the_org_and_the_room_and_no_version_at_all()
    {
        var w = await f.SkillWorldAsync();
        var roomSkill = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, SkillTestData.ReachOf(w.Shared), "room-steps", "1. Build.");
        var agents = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "shared-steps", "1. Ship.");

        var (member, memberTarget, memberReads) = await EraseLoadAsync(agents.Id, w.MemberA);
        var (outsider, outsiderTarget, outsiderReads) = await EraseLoadAsync(roomSkill.Id, w.Guest);

        await ShouldRefuseAsync(member, 403, "a member who may see the agent's own skill and not erase it");
        await ShouldRefuseAsync(outsider, 404, "a guest the room's skill is hidden from");
        foreach (var (target, reads) in new[] { (memberTarget, memberReads), (outsiderTarget, outsiderReads) })
        {
            target.ShouldBe(SkillActTarget.None, "a refusal is handed nothing");
            reads.Touched(SkillTable).ShouldBeTrue("the gate reads the skill");
        }
        memberReads.Commands.ShouldBe(1 + SnapshotCommands, "the skill, the org's (the agent's own has no room; the caller is the middleware's)");
        outsiderReads.Commands.ShouldBe(1 + SnapshotCommands, "the skill, the org's: a skill that cannot be seen is not read further");

        // Control: an admin may erase the agent's own, a person of the room the room's. Delete reads no version, allowed or not.
        var (admin, adminTarget, adminReads) = await EraseLoadAsync(agents.Id, w.Admin);
        var (inRoom, inRoomTarget, inRoomReads) = await EraseLoadAsync(roomSkill.Id, w.MemberA);
        admin.ShouldBeSameAs(WolverineContinue.NoProblems);
        inRoom.ShouldBeSameAs(WolverineContinue.NoProblems);
        adminTarget.Skill.ShouldNotBeNull().Id.ShouldBe(agents.Id);
        inRoomTarget.Room.ShouldNotBeNull().Id.ShouldBe(w.Shared);
        foreach (var reads in new[] { memberReads, outsiderReads, adminReads, inRoomReads }) reads.Touched(SkillVersionTable).ShouldBeFalse();
        inRoomReads.Commands.ShouldBe(1 + SnapshotCommands + 1, "the room's skill reads its room too");
    }

    // ---- what people read of skills: the loaders of the page, a version, the lists and the chat's notices ----

    [Fact]
    public async Task a_refused_skill_page_or_version_is_read_nothing_beyond_the_skill_and_the_org()
    {
        var w = await f.SkillWorldAsync();
        var skill = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, SkillTestData.ReachOf(w.PrivateA), "a-steps", "1. A.", privateTo: w.MemberA);
        var other = await PersonAsync(w.MemberB);
        var owner = await PersonAsync(w.MemberA);

        async Task<(ProblemDetails Result, object? Read, QueryCounter Reads)> PageAsync(Person caller)
        {
            var reads = new QueryCounter();
            await using var q = f.Query();
            q.Logger = reads;
            var (result, shown, names) = await GetSkillEndpoint.LoadAsync(skill.Id, caller, q, new MartenConversationReader(q), CancellationToken.None);
            (shown is null).ShouldBe(names is null);
            return (result, shown, reads);
        }
        async Task<(ProblemDetails Result, object? Read, QueryCounter Reads)> VersionAsync(Person caller)
        {
            var reads = new QueryCounter();
            await using var q = f.Query();
            q.Logger = reads;
            var (result, version) = await GetSkillVersionEndpoint.LoadAsync(skill.Id, 1, caller, q, CancellationToken.None);
            return (result, version, reads);
        }

        foreach (var (what, refused) in new[] { ("page", await PageAsync(other)), ("version", await VersionAsync(other)) })
        {
            await ShouldRefuseAsync(refused.Result, 404, $"the {what}, for a member the skill is hidden from");
            refused.Read.ShouldBeNull($"a refused {what} is handed nothing");
            refused.Reads.Touched(SkillTable).ShouldBeTrue("the gate reads the skill");
            refused.Reads.Touched(SkillVersionTable).ShouldBeFalse($"a refused {what} is read no version");
            refused.Reads.Commands.ShouldBe(1 + SnapshotCommands, "the skill and the org's: a skill that cannot be seen is not read further");
        }
        // Control: its person is let through, and then the versions are read.
        foreach (var (what, allowed) in new[] { ("page", await PageAsync(owner)), ("version", await VersionAsync(owner)) })
        {
            allowed.Result.ShouldBeSameAs(WolverineContinue.NoProblems, what);
            allowed.Read.ShouldNotBeNull(what);
            allowed.Reads.Touched(SkillVersionTable).ShouldBeTrue(what);
        }
    }

    [Fact]
    public async Task a_refused_agent_read_is_read_nothing_but_the_agent()
    {
        var w = await f.SkillWorldAsync();
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "agent-steps", "1. Everyone.");
        // A person of another org, stored straight in (a second org cannot be set up through the API).
        var stranger = new Person { Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), Role = OrgRole.Admin, DisplayName = "Stranger" };
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(stranger);
            await s.SaveChangesAsync();
        }
        var member = await PersonAsync(w.MemberA);
        // The agent is Wolverine's load of the route's id ([Entity(Required = false)]), read before the loader runs: as the caller is.
        Meshstead.Agents.AgentDefinition agent;
        await using (var q = f.Query()) agent = (await q.LoadAsync<Meshstead.Agents.AgentDefinition>(SkillWorld.Agent)).ShouldNotBeNull();

        async Task<(ProblemDetails Result, bool Handed, QueryCounter Reads)> ListAsync(Meshstead.Agents.AgentDefinition? named, Person caller)
        {
            var reads = new QueryCounter();
            await using var q = f.Query();
            q.Logger = reads;
            var (result, listing, names) = await ListSkillsEndpoint.LoadAsync(named, caller, q, new NoBundledSkills(), CancellationToken.None);
            return (result, listing is not null || names is not null, reads);
        }
        async Task<(ProblemDetails Result, bool Handed, QueryCounter Reads)> ChangesAsync(Meshstead.Agents.AgentDefinition? named, Person caller)
        {
            var reads = new QueryCounter();
            await using var q = f.Query();
            q.Logger = reads;
            var (result, recent, names) = await ListSkillChangesEndpoint.LoadAsync(named, caller, q, new MartenConversationReader(q),
                TimeProvider.System, CancellationToken.None);
            return (result, recent is not null || names is not null, reads);
        }

        foreach (var (what, refused) in new[]
                 {
                     ("list, another org's agent", await ListAsync(agent, stranger)), ("changes, another org's agent", await ChangesAsync(agent, stranger)),
                     ("list, no agent", await ListAsync(null, member)), ("changes, no agent", await ChangesAsync(null, member)),
                 })
        {
            await ShouldRefuseAsync(refused.Result, 404, $"the {what}");
            refused.Handed.ShouldBeFalse($"a refused {what} is handed nothing");
            refused.Reads.Commands.ShouldBe(0, $"the {what}: nothing past the agent, which Wolverine loaded");
        }
        foreach (var (what, allowed) in new[] { ("list", await ListAsync(agent, member)), ("changes", await ChangesAsync(agent, member)) })
        {
            allowed.Result.ShouldBeSameAs(WolverineContinue.NoProblems, what);
            allowed.Handed.ShouldBeTrue(what);
            allowed.Reads.Touched(SkillTable).ShouldBeTrue(what);
        }
    }

    [Fact]
    public async Task a_refused_read_of_a_chats_notices_is_read_no_skill()
    {
        var w = await f.SkillWorldAsync();
        var thread = await f.StartThreadAsync(w.MemberA, w.Shared);
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, SkillTestData.ReachOf(w.Shared), "room-steps", "1. Build.");

        async Task<(ProblemDetails Result, object? Read, QueryCounter Reads)> LoadAsync(Guid person)
        {
            var caller = await PersonAsync(person);
            var reads = new QueryCounter();
            await using var q = f.Query();
            q.Logger = reads;
            var (result, changes) = await ListThreadSkillChangesEndpoint.LoadAsync(thread, caller, q, CancellationToken.None);
            return (result, changes, reads);
        }

        var refused = await LoadAsync(w.Guest);
        await ShouldRefuseAsync(refused.Result, 404, "a guest outside the chat's room");
        refused.Read.ShouldBeNull("a refusal is handed nothing");
        refused.Reads.Commands.ShouldBe(2, "the chat and its room");
        refused.Reads.Touched(SkillTable).ShouldBeFalse();
        refused.Reads.Touched(SkillVersionTable).ShouldBeFalse();

        var allowed = await LoadAsync(w.MemberA);
        allowed.Result.ShouldBeSameAs(WolverineContinue.NoProblems);
        allowed.Read.ShouldNotBeNull();
        allowed.Reads.Touched(SkillVersionTable).ShouldBeTrue("control: once allowed, the chat's changes are read");
    }

    /// <summary>What the old <see cref="IResult"/> answer wrote, with the test host's services: the bytes a skill act sent before.</summary>
    private async Task<ProblemWire.Written> OldWireAsync(IResult result)
    {
        using var scope = f.Host.Services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        using var body = new MemoryStream();
        context.Response.Body = body;
        await result.ExecuteAsync(context);
        return new ProblemWire.Written(context.Response.StatusCode, context.Response.ContentType, System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }

    [Fact]
    public async Task a_skill_verdict_is_the_continue_by_reference_or_a_new_refusal_and_a_conflict_keeps_its_bytes()
    {
        SkillGate.Allowed.Problem().ShouldBeSameAs(WolverineContinue.NoProblems);
        await ShouldRefuseAsync(SkillGate.Forbidden.Problem(), 403, "a gate's Forbidden");
        await ShouldRefuseAsync(SkillGate.NotFound.Problem(), 404, "a gate's NotFound");
        // Fail closed: a verdict the switch does not name refuses, as if the skill did not exist.
        await ShouldRefuseAsync(((SkillGate)99).Problem(), 404, "an unnamed gate verdict");

        SkillActAnswer.Done.Problem().ShouldBeSameAs(WolverineContinue.NoProblems);
        await ShouldRefuseAsync(SkillActAnswer.NotFound.Problem(), 404, "a decision's nothing to act on");
        await ShouldRefuseAsync(new SkillActAnswer((SkillActResult)99).Problem(), 404, "an unnamed decision");

        // A new instance each time: the writer fills in Type and Title on the object it is given.
        SkillGate.Forbidden.Problem().ShouldNotBeSameAs(SkillGate.Forbidden.Problem());
        SkillActAnswer.NotFound.Problem().ShouldNotBeSameAs(SkillActAnswer.NotFound.Problem());

        // A conflict is the 409 with its sentence, byte for byte what Results.Problem wrote before (an apostrophe and all).
        foreach (var title in new[] { SkillCopy.ChangedSinceShown, SkillCopy.SharedNameHidden, SkillCopy.TooManyShared, SkillCopy.NameTakenNow,
                     SkillCopy.VersionNotKept, SkillCopy.TooManyToBringBack })
        {
            var conflict = SkillActAnswer.Conflict(title).Problem();
            conflict.ShouldNotBeSameAs(WolverineContinue.NoProblems);
            (conflict.Status, conflict.Title).ShouldBe((409, title));
            var wire = await ProblemWire.WriteAsync(f, conflict);
            wire.ShouldBe(await OldWireAsync(Results.Problem(statusCode: StatusCodes.Status409Conflict, title: title)), title);
            (wire.Status, wire.ContentType).ShouldBe((409, ProblemBodies.ContentType));
        }
    }
}
