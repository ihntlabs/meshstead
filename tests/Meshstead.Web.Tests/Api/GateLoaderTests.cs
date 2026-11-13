using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Admin;
using Meshstead.Web.Auth;
using Meshstead.Web.Lifecycle;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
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

    /// <summary>An admin, the room's owner, a member of the room, and an outsider; the room holds two chats.</summary>
    private sealed record Org(Guid Admin, Guid Owner, Guid Member, Guid Outsider, Guid Room);

    private async Task<Org> OrgAsync()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var owner = (await f.AddPersonAsync(admin, "Owner")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;
        await f.CreateAgentAsync(admin);
        var room = await f.CreateSharedRoomAsync(owner, "Room display name", [owner, member], ["jules"]);
        await f.StartThreadAsync(owner, room, "First chat");
        await f.StartThreadAsync(member, room, "Second chat");
        return new Org(admin, owner, member, outsider, room);
    }

    private const string ChatTable = "mt_doc_conversationthread";
    private const string RoomTable = "mt_doc_room";

    /// <summary>The loader's answer, and (in <paramref name="reads"/>) every command it ran: what it read, not only what it returned.</summary>
    private async Task<(IResult Result, RoomDeleteAsk Ask, QueryCounter Reads)> DeleteLoadAsync(Guid room, Guid person)
    {
        var reads = new QueryCounter();
        await using var q = f.Query();
        q.Logger = reads;
        var (result, ask) = await DeleteRoomEndpoint.LoadAsync(room, Principal(person), q, CancellationToken.None);
        return (result, ask, reads);
    }

    [Fact]
    public async Task a_refused_room_delete_reads_no_chats()
    {
        var org = await OrgAsync();

        var (member, memberAsk, memberReads) = await DeleteLoadAsync(org.Room, org.Member);
        var (outsider, outsiderAsk, outsiderReads) = await DeleteLoadAsync(org.Room, org.Outsider);

        member.ShouldBeOfType<StatusCodeHttpResult>().StatusCode.ShouldBe(403);
        outsider.ShouldBeOfType<NotFound>();
        foreach (var (who, ask) in new[] { (org.Member, memberAsk), (org.Outsider, outsiderAsk) })
        {
            ask.Caller.Id.ShouldBe(who);
            ask.Room.ShouldBeNull("a refusal is not handed the room");
            ask.Chats.ShouldBe(0, "a refusal is not counted any chats");
            ask.Asked.ShouldBeNull();
        }

        // What it read, not only what it holds: no command touched the chats before the gate decided.
        memberReads.Touched(RoomTable).ShouldBeTrue("the gate reads the room");
        memberReads.Touched(ChatTable).ShouldBeFalse("a refused member is not counted any chats");
        outsiderReads.Touched(RoomTable).ShouldBeTrue("the gate reads the room");
        outsiderReads.Touched(ChatTable).ShouldBeFalse("a refused outsider is not counted any chats");

        // Control: the owner is let through, with the room and its two chats counted.
        var (owner, ownerAsk, ownerReads) = await DeleteLoadAsync(org.Room, org.Owner);
        (owner is WolverineContinue).ShouldBeTrue();
        ownerReads.Touched(ChatTable).ShouldBeTrue("once allowed, the chats are counted");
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

        (asker is WolverineContinue).ShouldBeTrue("the person who asked");
        (admin is WolverineContinue).ShouldBeTrue("an admin of the org");
        other.ShouldBeOfType<NotFound>("not the asker and not an admin: 404, though they own the room");
        foreach (var reads in new[] { askerReads, adminReads, otherReads })
        {
            reads.Touched("mt_doc_roomdeletion").ShouldBeTrue("the earlier record is the gate's first read");
            reads.Touched(RoomTable).ShouldBeFalse("the room gate is not consulted, so the room is not read");
            reads.Touched(ChatTable).ShouldBeFalse();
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

    /// <summary>The loader's answer for a hand-over to <paramref name="target"/>, and every command it ran.</summary>
    private async Task<(IResult Result, Room? Room, Person Caller, TransferTarget Target, QueryCounter Reads)> TransferLoadAsync(Guid room, Guid person, Guid target)
    {
        var reads = new QueryCounter();
        await using var q = f.Query();
        q.Logger = reads;
        var (result, loaded, caller, found) = await TransferRoomEndpoint.LoadAsync(room, new TransferRoom(target), Principal(person), q, CancellationToken.None);
        return (result, loaded, caller, found, reads);
    }

    [Fact]
    public async Task a_refused_transfer_reads_no_target()
    {
        var org = await OrgAsync();

        // Both name the owner, a valid non-guest member of the room, as the target.
        var (member, memberRoom, memberCaller, memberTarget, memberReads) = await TransferLoadAsync(org.Room, org.Member, org.Owner);
        var (outsider, outsiderRoom, outsiderCaller, outsiderTarget, outsiderReads) = await TransferLoadAsync(org.Room, org.Outsider, org.Owner);

        member.ShouldBeOfType<StatusCodeHttpResult>().StatusCode.ShouldBe(403);
        outsider.ShouldBeOfType<NotFound>();
        foreach (var (who, room, caller, target, reads) in new[]
                 {
                     (org.Member, memberRoom, memberCaller, memberTarget, memberReads),
                     (org.Outsider, outsiderRoom, outsiderCaller, outsiderTarget, outsiderReads),
                 })
        {
            room.ShouldBeNull("a refusal is not handed the room");
            caller.Id.ShouldBe(who);
            target.ShouldBeSameAs(TransferTarget.None, "a refusal is handed no target");
            // What it read, not only what it holds: the gate read the caller and the room, and nothing looked up the target.
            reads.Bound(who).ShouldBeTrue("the gate reads the caller");
            reads.Touched(RoomTable).ShouldBeTrue("the gate reads the room");
            reads.Bound(org.Owner).ShouldBeFalse("the target is read only once the gate has allowed the caller");
            // Whatever its shape (by id, by a batch of ids, a query), an extra read is an extra command: the gate's own are two.
            reads.Commands.ShouldBe(GateCommands, "the caller, then the room: nothing read for the target");
            reads.CommandsTouching(PersonTable).ShouldBe(1, "only the caller is read as a person");
        }

        // Control: the owner is let through, and the target is read (as a person) and holds its role.
        var (allowed, room2, caller2, target2, ownerReads) = await TransferLoadAsync(org.Room, org.Owner, org.Member);
        (allowed is WolverineContinue).ShouldBeTrue();
        room2.ShouldNotBeNull().Id.ShouldBe(org.Room);
        caller2.Id.ShouldBe(org.Owner);
        ownerReads.Bound(org.Member).ShouldBeTrue("once allowed, the target is read");
        ownerReads.Commands.ShouldBe(GateCommands + 1, "the gate's reads, and the target's");
        ownerReads.CommandsTouching(PersonTable).ShouldBe(2, "the caller, then the target");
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

        var (missingResult, _, _, missing, _) = await TransferLoadAsync(org.Room, org.Owner, Guid.NewGuid());
        var (elsewhereResult, _, _, other, otherReads) = await TransferLoadAsync(org.Room, org.Owner, elsewhere);

        (missingResult is WolverineContinue).ShouldBeTrue("the gate allowed the owner: only the target is empty");
        (elsewhereResult is WolverineContinue).ShouldBeTrue();
        missing.ShouldBeSameAs(TransferTarget.None, "no such person");
        otherReads.Bound(elsewhere).ShouldBeTrue("control: the person was read");
        other.ShouldBeSameAs(TransferTarget.None, "a person of another org has no role here");
    }

    /// <summary>The loader's answer for <paramref name="person"/> setting the room's people to <paramref name="people"/>, and every command it ran.</summary>
    private async Task<(IResult Result, Room? Room, Person Caller, OrgPeople Org, QueryCounter Reads)> PeopleLoadAsync(Guid room, Guid person, params Guid[] people)
    {
        var reads = new QueryCounter();
        await using var q = f.Query();
        q.Logger = reads;
        var (result, loaded, caller, org) = await SetRoomPeopleEndpoint.LoadAsync(room, [.. people], Principal(person), q, CancellationToken.None);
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

        member.ShouldBeOfType<StatusCodeHttpResult>().StatusCode.ShouldBe(403);
        outsider.ShouldBeOfType<NotFound>();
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
            // What it read, not only what it holds: the gate's two reads, as one person lookup and one room lookup, and no more.
            reads.Bound(who).ShouldBeTrue("the gate reads the caller");
            reads.Touched(RoomTable).ShouldBeTrue("the gate reads the room");
            reads.Commands.ShouldBe(GateCommands, "the caller, then the room: the org is not read for them");
            reads.CommandsTouching(PersonTable).ShouldBe(1, "only the caller is read as a person");
            // And no read folded into the gate's own commands: the person asked for is not looked up.
            reads.Bound(asked).ShouldBeFalse("the people asked for are read only once the gate has allowed the caller");
        }

        // One allowed row per clause of the people read, each where that clause alone stops it:
        // the owner is the caller (leaving), the owner is not in the room (away), the list keeps the owner (keeping).

        // The owner's plain change: the ids are read (all four people of the org), the people are not.
        var (plain, _, _, plainOrg, plainReads) = await PeopleLoadAsync(org.Room, org.Owner, org.Owner, org.Member, org.Outsider);
        (plain is WolverineContinue).ShouldBeTrue();
        plainOrg.Ids.ShouldBe(everyone, ignoreOrder: true);
        plainOrg.People.ShouldBeNull();
        plainReads.Commands.ShouldBe(GateCommands + 1, "the gate's reads, and the ids");
        plainReads.CommandsTouching(PersonTable).ShouldBe(2, "the caller, then the ids");

        // The owner taking themselves out is refused later (409), so the people are not read for them either.
        var (leaving, _, _, leavingOrg, leavingReads) = await PeopleLoadAsync(org.Room, org.Owner, org.Member);
        (leaving is WolverineContinue).ShouldBeTrue("Validate, not the loader, refuses the owner leaving");
        leavingOrg.Ids.ShouldBe(everyone, ignoreOrder: true);
        leavingOrg.People.ShouldBeNull("the owner removing themselves is refused 409 before anyone is handed the room on");
        leavingReads.Commands.ShouldBe(GateCommands + 1);
        leavingReads.CommandsTouching(PersonTable).ShouldBe(2);

        // An admin who is not the owner changing the list without taking the owner out: no people.
        var (keeping, _, _, keepingOrg, keepingReads) = await PeopleLoadAsync(org.Room, org.Admin, org.Owner, org.Member, org.Outsider);
        (keeping is WolverineContinue).ShouldBeTrue();
        keepingOrg.Ids.ShouldBe(everyone, ignoreOrder: true);
        keepingOrg.People.ShouldBeNull();
        keepingReads.Commands.ShouldBe(GateCommands + 1);
        keepingReads.CommandsTouching(PersonTable).ShouldBe(2);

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
        (outside is WolverineContinue).ShouldBeTrue();
        outsideRoom.ShouldNotBeNull().Owner.ShouldBe(org.Owner);
        outsideRoom.People.ShouldNotContain(org.Owner);
        outsideOrg.Ids.ShouldBe(everyone, ignoreOrder: true);
        outsideOrg.People.ShouldBeNull("an owner outside the room is not taken out by the list");
        outsideReads.Commands.ShouldBe(GateCommands + 1);
        outsideReads.CommandsTouching(PersonTable).ShouldBe(2);

        // An admin who is not the owner taking the owner out: the org's people are read too, as one more query.
        var (removing, _, removingCaller, removingOrg, removingReads) = await PeopleLoadAsync(org.Room, org.Admin, org.Member);
        (removing is WolverineContinue).ShouldBeTrue();
        removingCaller.Id.ShouldBe(org.Admin);
        removingOrg.Ids.ShouldBe(everyone, ignoreOrder: true);
        removingOrg.People.ShouldNotBeNull().Select(p => p.Id).ShouldBe(everyone, ignoreOrder: true);
        removingOrg.People.ShouldAllBe(p => p.OrgId == removingCaller.OrgId);
        removingReads.Commands.ShouldBe(GateCommands + 2, "the gate's reads, the ids, and the people");
        removingReads.CommandsTouching(PersonTable).ShouldBe(3, "the caller, the ids, the people");
    }
}
