using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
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
}
