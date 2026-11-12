using System.Text.Json;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;

namespace Meshstead.Web.Tests.Leak;

/// <summary>The managing gate hands a room only to someone allowed to manage it, and a room being deleted is gone to both gates.</summary>
[Collection("meshstead")]
public class LifecycleLeakTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Person> PersonAsync(Guid id)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<Person>(id))!;
    }

    private async Task<(RoomGate Gate, Room? Room)> ManagedAsync(Guid room, Guid caller)
    {
        await using var q = f.Query();
        return await q.ManagedRoomAsync(room, await PersonAsync(caller), CancellationToken.None);
    }

    private async Task<Room?> MemberAsync(Guid room, Guid caller)
    {
        await using var q = f.Query();
        return await q.MemberRoomAsync(room, await PersonAsync(caller), CancellationToken.None);
    }

    [Fact]
    public async Task the_managed_gate_returns_no_room_to_a_member_or_an_outsider()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var owner = (await f.AddPersonAsync(admin, "Owner")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;
        await f.CreateAgentAsync(admin);
        var room = await f.CreateSharedRoomAsync(owner, "Room", [member], ["jules"]);

        var forMember = await ManagedAsync(room, member);
        forMember.Gate.ShouldBe(RoomGate.Forbidden);
        forMember.Room.ShouldBeNull();
        var forOutsider = await ManagedAsync(room, outsider);
        forOutsider.Gate.ShouldBe(RoomGate.NotFound);
        forOutsider.Room.ShouldBeNull();
        var forNobody = await ManagedAsync(Guid.NewGuid(), admin);
        forNobody.Gate.ShouldBe(RoomGate.NotFound);
        forNobody.Room.ShouldBeNull();

        // Control: the owner, and an admin who is not in the room, are handed it.
        var forOwner = await ManagedAsync(room, owner);
        forOwner.Gate.ShouldBe(RoomGate.Allowed);
        forOwner.Room.ShouldNotBeNull().Id.ShouldBe(room);
        var forAdmin = await ManagedAsync(room, admin);
        forAdmin.Gate.ShouldBe(RoomGate.Allowed);
        forAdmin.Room.ShouldNotBeNull().People.ShouldNotContain(admin);
    }

    [Fact]
    public async Task a_room_being_deleted_is_gone_to_both_gates_and_both_lists()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var owner = (await f.AddPersonAsync(admin, "Owner")).PersonId;
        await f.CreateAgentAsync(admin);
        var room = await f.CreateSharedRoomAsync(owner, "Room", [admin], ["jules"]);

        // Control: before, both gates and both lists have it.
        (await MemberAsync(room, owner)).ShouldNotBeNull();
        (await ManagedAsync(room, owner)).Gate.ShouldBe(RoomGate.Allowed);
        (await ListedAsync(owner, "/api/rooms")).ShouldContain(room);
        (await ListedAsync(admin, "/api/admin/rooms")).ShouldContain(room);

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var r = (await session.LoadAsync<Room>(room))!;
            r.DeletingAt = f.Clock.GetUtcNow();
            session.Store(r);
            await session.SaveChangesAsync();
        }

        (await MemberAsync(room, owner)).ShouldBeNull();
        (await MemberAsync(room, admin)).ShouldBeNull();
        (await ManagedAsync(room, owner)).ShouldBe((RoomGate.NotFound, null));
        (await ManagedAsync(room, admin)).ShouldBe((RoomGate.NotFound, null));
        (await ListedAsync(owner, "/api/rooms")).ShouldNotContain(room);
        (await ListedAsync(admin, "/api/admin/rooms")).ShouldNotContain(room);
    }

    private async Task<List<Guid>> ListedAsync(Guid caller, string url)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(caller); s.Get.Url(url); s.StatusCodeShouldBe(200); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetGuid()).ToList();
    }
}
