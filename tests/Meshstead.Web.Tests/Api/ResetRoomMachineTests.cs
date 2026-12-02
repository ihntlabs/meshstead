using Marten;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>Whoever looks after a shared room resets its machine: the sandbox is asked then and there, and the room is told.</summary>
[Collection("meshstead")]
public class ResetRoomMachineTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task the_owner_and_an_admin_reset_a_rooms_machine_and_a_member_does_not()
    {
        var (admin, owner, member, room) = await RoomAsync();

        (await ResetAsync(member, room)).ShouldBe(403);
        f.Sandbox.Stopped.ShouldBeEmpty();

        (await ResetAsync(owner, room)).ShouldBe(204);
        (await ResetAsync(admin, room)).ShouldBe(204);
        f.Sandbox.Stopped.ShouldBe([WorkspaceKey.ForRoom(room, "jules"), WorkspaceKey.ForRoom(room, "jules")]);
        (await ResetsToldAsync(room)).ShouldBe([owner, admin]);
    }

    [Fact]
    public async Task a_private_room_has_no_reset()
    {
        var (_, owner, _, _) = await RoomAsync();
        var mine = Room.PrivateRoomId(new(owner), new("jules"));

        (await ResetAsync(owner, mine)).ShouldBe(404);
        f.Sandbox.Stopped.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_sandbox_that_cannot_be_reached_is_a_503_and_nothing_is_told()
    {
        var (_, owner, _, room) = await RoomAsync();
        f.Sandbox.Down = true;

        (await ResetAsync(owner, room)).ShouldBe(503);
        (await ResetsToldAsync(room)).ShouldBeEmpty();
    }

    private async Task<(Guid Admin, Guid Owner, Guid Member, Guid Room)> RoomAsync()
    {
        var admin = (await f.SetupOrgAsync("Admin", "Org")).PersonId;
        var owner = (await f.AddPersonAsync(admin, "Owner")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        await f.CreateAgentAsync(admin, provider: "fake", tools: ["terminal"]);
        return (admin, owner, member, await f.CreateSharedRoomAsync(owner, "Garden", [member], ["jules"]));
    }

    private async Task<int> ResetAsync(Guid caller, Guid room)
    {
        var status = 0;
        await f.Host.TrackActivity().ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var r = await f.Host.Scenario(s =>
            {
                s.AsPerson(caller);
                s.Post.Url($"/api/rooms/{room}/machine/reset");
                s.IgnoreStatusCode();
            });
            status = r.Context.Response.StatusCode;
        }));
        return status;
    }

    private async Task<IReadOnlyList<Guid>> ResetsToldAsync(Guid room)
    {
        await using var session = f.Host.DocumentStore().QuerySession();
        var notices = await session.Query<RoomNotice>().Where(n => n.RoomId == room && n.Kind == RoomEventKind.MachineReset).OrderBy(n => n.At).ToListAsync();
        return [.. notices.Select(n => n.Actor)];
    }
}
