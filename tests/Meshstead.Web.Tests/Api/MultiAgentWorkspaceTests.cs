using System.IO.Compression;
using System.Text.Json;
using Alba;
using Meshstead.Agents;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Admin;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// Shared rooms use a single workspace per room (<c>r-{room}</c>): all agents in the room share the same sandbox, collapse to
/// one workspace picker entry, can read each other's files directly, stop only when the room empties or its effective
/// <c>MachineContainers</c> flag drops from true to false, report a single workspace in room loss counts and
/// <c>workspace.zip</c>, and clean up both <c>r-{room}</c> and legacy <c>r-{room}-{agent}</c> on room deletion.
/// </summary>
[Collection("meshstead")]
public class MultiAgentWorkspaceTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task two_agents_in_one_shared_room_share_workspace_collapse_picker_and_read_each_others_files()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        await f.CreateAgentAsync(admin, "jules", provider: "fake", displayName: "Jules", tools: CheckpointTestData.Tools);
        await f.CreateAgentAsync(admin, "sage", provider: "fake", displayName: "Sage", tools: CheckpointTestData.Tools);
        var room = await f.CreateSharedRoomAsync(admin, "Engineering", [admin, member], ["jules", "sage"]);
        var thread = await f.StartThreadAsync(admin, room, "Build");

        var julesTurn = await f.WriteAsync(thread, admin, [admin, member], "shared.txt", "by jules", agent: "jules");
        await f.SettleAsync(thread, julesTurn);

        var roomKey = WorkspaceKey.ForRoom(room);
        f.Sandbox.Files[roomKey]["shared.txt"].ShouldBe("by jules");

        // Agent B ("sage") reads Agent A's ("jules") file directly in the same shared workspace.
        var readResult = await f.CallAsync(thread, member, [admin, member], Guid.NewGuid(), "read_file",
            JsonSerializer.Serialize(new { path = "shared.txt" }), agent: "sage");
        readResult.Outcome.ShouldBe(ToolOutcome.Succeeded, readResult.Content);
        readResult.Content.ShouldContain("by jules");

        var sageTurn = await f.WriteAsync(thread, member, [admin, member], "notes.txt", "by sage", agent: "sage");
        await f.SettleAsync(thread, sageTurn);

        // Both agents' turns ran in the single shared room workspace, so /workspaces collapses to 1 entry.
        var workspacesResp = await f.Host.Scenario(s => { s.AsPerson(admin); s.Get.Url($"/api/threads/{thread}/workspaces"); s.StatusCodeShouldBe(200); });
        var views = JsonSerializer.Deserialize<List<ThreadWorkspaceView>>(await workspacesResp.ReadAsTextAsync(), WebJson)!;
        views.Count.ShouldBe(1);
        views[0].Group.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task removing_agent_stops_only_when_empty_or_containers_drop_and_delete_cleans_shared_and_legacy()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        await f.CreateAgentAsync(admin, "jules", provider: "echo", displayName: "Jules", tools: CheckpointTestData.Tools);
        await f.CreateAgentAsync(admin, "sage", provider: "echo", displayName: "Sage", tools: CheckpointTestData.Tools);
        await f.CreateAgentAsync(admin, "boxy", provider: "echo", displayName: "Boxy", tools: CheckpointTestData.Tools);
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var boxy = (await s.LoadAsync<AgentDefinition>("boxy"))!;
            boxy.MachineContainers = true;
            s.Store(boxy);
            await s.SaveChangesAsync();
        }
        var room = await f.CreateSharedRoomAsync(admin, "Engineering", [admin, member], ["jules", "sage", "boxy"]);
        var roomKey = WorkspaceKey.ForRoom(room);

        // Removing 1 of 3 agents (jules, no containers) keeps boxy + sage: does NOT stop r-{room}.
        await PutRoomAgentsAsync(admin, room, ["sage", "boxy"]);
        f.Sandbox.Stopped.ShouldBeEmpty();

        // Removing boxy drops effective MachineContainers from true -> false: stops r-{room}.
        await PutRoomAgentsAsync(admin, room, ["sage"]);
        f.Sandbox.Stopped.ShouldBe([roomKey]);

        // Removing the last agent (sage) empties the room: stops r-{room}.
        await PutRoomAgentsAsync(admin, room, []);
        f.Sandbox.Stopped.ShouldBe([roomKey, roomKey]);

        // Deleting the room cleans up r-{room} PLUS legacy r-{room}-{agent} for current and former agents.
        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Delete.Url($"/api/rooms/{room}");
                s.StatusCodeShouldBe(202);
            });
        }));

        f.Sandbox.DeletedWorkspaces.ShouldBe(
            [
                roomKey,
                WorkspaceKey.ForRoom(room, "jules"),
                WorkspaceKey.ForRoom(room, "boxy"),
                WorkspaceKey.ForRoom(room, "sage"),
            ],
            ignoreOrder: true);
    }

    [Fact]
    public async Task multi_agent_room_loss_and_download_use_single_shared_workspace_zip()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        await f.CreateAgentAsync(admin, "jules", provider: "echo", displayName: "Jules");
        await f.CreateAgentAsync(admin, "sage", provider: "echo", displayName: "Sage");
        var room = await f.CreateSharedRoomAsync(admin, "Engineering", [admin, member], ["jules", "sage"]);

        var roomKey = WorkspaceKey.ForRoom(room);
        f.Sandbox.Usage[roomKey] = new WorkspaceUsage(7, 2_000, false);
        byte[] roomZip = [1, 2, 3, 4, 5];
        f.Sandbox.Zips[roomKey] = roomZip;

        var lossResp = await f.Host.Scenario(s => { s.AsPerson(admin); s.Get.Url($"/api/rooms/{room}/loss"); s.StatusCodeShouldBe(200); });
        using var lossJson = JsonDocument.Parse(await lossResp.ReadAsTextAsync());
        lossJson.RootElement.GetProperty("workspace").GetString().ShouldBe("known");
        lossJson.RootElement.GetProperty("workspaceFiles").GetInt64().ShouldBe(7);
        lossJson.RootElement.GetProperty("workspaceBytes").GetInt64().ShouldBe(2_000);

        var dlResp = await f.Host.Scenario(s => { s.AsPerson(admin); s.Get.Url($"/api/rooms/{room}/download"); s.StatusCodeShouldBe(200); });
        var body = dlResp.Context.Response.Body;
        if (body.CanSeek) body.Position = 0;
        using var archive = new ZipArchive(body, ZipArchiveMode.Read);
        var entries = archive.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var stream = e.Open();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        });
        entries.Keys.ShouldBe(["workspace.zip"]);
        entries["workspace.zip"].ShouldBe(roomZip);
    }

    [Fact]
    public async Task machine_flags_for_shared_room_is_true_if_any_room_agent_has_containers()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        await f.CreateAgentAsync(admin, "plain", provider: "echo", displayName: "Plain");
        await f.CreateAgentAsync(admin, "boxy", provider: "echo", displayName: "Boxy");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var boxy = (await s.LoadAsync<AgentDefinition>("boxy"))!;
            boxy.MachineContainers = true;
            s.Store(boxy);
            await s.SaveChangesAsync();
        }
        var withBoxy = await f.CreateSharedRoomAsync(admin, "BoxyRoom", [admin], ["plain", "boxy"]);
        var plainOnly = await f.CreateSharedRoomAsync(admin, "PlainRoom", [admin], ["plain"]);
        var flags = new MartenMachineFlags(f.Host.DocumentStore());

        (await flags.ForKeyAsync(WorkspaceKey.ForRoom(withBoxy), default)).ShouldBe(true);
        (await flags.ForKeyAsync(WorkspaceKey.ForRoom(plainOnly), default)).ShouldBe(false);
    }

    private async Task PutRoomAgentsAsync(Guid caller, Guid room, string[] agents) =>
        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(caller);
                s.Put.Json(agents).ToUrl($"/api/rooms/{room}/agents");
                s.StatusCodeShouldBe(204);
            });
        }));
}
