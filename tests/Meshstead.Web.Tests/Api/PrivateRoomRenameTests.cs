using System.Text.Json;
using Alba;
using Marten;
using Meshstead.Agents;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class PrivateRoomRenameTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task renaming_an_agent_updates_its_private_rooms_and_list_rooms_always_uses_current_display_name()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        await f.CreateAgentAsync(admin, "stevie", provider: "echo", displayName: "Stevie");

        // Open the private room while the agent is still named "Stevie".
        var openRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Url("/api/agents/stevie/private-room");
            s.StatusCodeShouldBe(200);
        });
        var roomId = JsonDocument.Parse(await openRes.ReadAsTextAsync()).RootElement.GetProperty("roomId").GetGuid();

        // Rename Stevie -> SteveBot.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                displayName = "SteveBot",
                soul = "",
                provider = "echo",
                model = "echo-1",
            }).ToUrl("/api/agents/stevie");
            s.StatusCodeShouldBe(204);
        });

        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession())
        {
            var storedRoom = await session.LoadAsync<Room>(roomId);
            storedRoom.ShouldNotBeNull();
            storedRoom.Name.ShouldBe("SteveBot");
        }

        // Simulate a legacy private room whose stored Name is still stale ("Stevie").
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var storedRoom = await session.LoadAsync<Room>(roomId);
            storedRoom!.Name = "Stevie";
            session.Store(storedRoom);
            await session.SaveChangesAsync();
        }

        var listRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/rooms");
            s.StatusCodeShouldBe(200);
        });
        var rooms = JsonDocument.Parse(await listRes.ReadAsTextAsync()).RootElement.EnumerateArray().ToList();
        var privateRoom = rooms.Single(r => r.GetProperty("id").GetGuid() == roomId);
        privateRoom.GetProperty("name").GetString().ShouldBe("SteveBot");
    }
}
