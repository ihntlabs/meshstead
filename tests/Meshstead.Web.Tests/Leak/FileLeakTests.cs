using Marten;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Meshstead.Web.Tests.Api;
using Microsoft.AspNetCore.SignalR;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// What a shared file's live notice (<c>turnPart</c>) tells whom. It goes only to a connection whose person is in the room
/// now and may see the part, however open the connection still is: the part's visibility is its result's, and the hub
/// decides it per connection.
/// </summary>
[Collection("meshstead")]
public class FileLeakTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string[] PartIds(HubClient client) =>
        [.. client.Received.Where(r => r.Name == "turnPart").Select(r => r.Payload.GetProperty("part").GetProperty("partId").GetString()!)];

    /// <summary>
    /// A group-wide event sent after the parts: once it reaches a connection, anything sent to it before has too (the
    /// same device as in <c>tool_activity_reaches_room_members_only</c>), so what it did not receive it was never sent.
    /// </summary>
    private async Task SentinelAsync(Guid thread, params HubClient[] clients)
    {
        await f.Host.Services.GetRequiredService<IHubContext<ChatHub>>().Clients.Group(ChatHub.Group(thread)).SendAsync("sentinel", new { });
        foreach (var c in clients) await c.WaitForAsync((n, _) => n == "sentinel");
    }

    [Fact]
    public async Task a_turn_part_is_sent_only_to_connections_that_may_see_it()
    {
        var fam = await f.FamilyAsync();
        var turn = await f.StartTurnWithTwoOpenCallsAsync(fam.GThread, fam.Jeff, fam.Jeff, fam.Amanda);
        await using var owner = await HubClient.ConnectAsync(f, fam.Jeff);
        await using var member = await HubClient.ConnectAsync(f, fam.Amanda);
        await owner.JoinAsync(fam.GThread);
        await member.JoinAsync(fam.GThread);
        var privateRead = ArtifactIds.New();
        var forTheRoom = ArtifactIds.New();

        // The asker's own workspace was read: the result, and so the file, is for the asker alone, though the room is the group's.
        await f.ReplyWithFilesAsync(fam.GThread, turn, "c1", $"person:{fam.Jeff}", privateRead);
        // Control: a room-scoped file reaches both.
        await f.ReplyWithFilesAsync(fam.GThread, turn, "c2", $"room:{fam.G}", forTheRoom);
        await SentinelAsync(fam.GThread, owner, member);

        PartIds(owner).ShouldBe([privateRead, forTheRoom]);
        PartIds(member).ShouldBe([forTheRoom]);
    }

    [Fact]
    public async Task a_member_removed_before_the_part_gets_nothing()
    {
        var fam = await f.FamilyAsync();
        var turn = await f.StartTurnWithTwoOpenCallsAsync(fam.GThread, fam.Jeff, fam.Jeff, fam.Amanda);
        await using var owner = await HubClient.ConnectAsync(f, fam.Jeff);
        await using var member = await HubClient.ConnectAsync(f, fam.Amanda);
        await owner.JoinAsync(fam.GThread);
        await member.JoinAsync(fam.GThread);

        // Out of the room by a write that publishes nothing, so the member's connection is still in the thread's group, and the
        // part's scope is the whole org's, which visibility alone would show the member: only the send-time room check stops it.
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var room = (await session.LoadAsync<Room>(fam.G))!;
            room.People = [fam.Jeff];
            session.Store(room);
            await session.SaveChangesAsync();
        }
        var orgScope = Scope.Org(new OrgId(await f.OrgOfAsync(fam.Jeff))).ToString();
        var id = ArtifactIds.New();

        await f.ReplyWithFilesAsync(fam.GThread, turn, "c1", orgScope, id);
        await SentinelAsync(fam.GThread, owner, member);

        PartIds(owner).ShouldBe([id]); // control: the owner, still in the room, gets it
        PartIds(member).ShouldBeEmpty();
    }
}
