using System.IO.Compression;
using System.Text.Json;
using Alba;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// Shared rooms keep one workspace per listed agent (<c>r-{room}-{agent}</c>): agents in the same room work in separate
/// sandboxes, have separate workspace picker entries and independent undo points, stop when removed from the room, sum in
/// room loss counts, download per agent in <c>workspaces/{agent}.zip</c>, and clean up both current and former agents when the
/// room is deleted.
/// </summary>
[Collection("meshstead")]
public class MultiAgentWorkspaceTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task two_agents_in_one_shared_room_get_separate_workspaces_entries_and_undo_points()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        await f.CreateAgentAsync(admin, "jules", provider: "fake", displayName: "Jules", tools: CheckpointTestData.Tools);
        await f.CreateAgentAsync(admin, "sage", provider: "fake", displayName: "Sage", tools: CheckpointTestData.Tools);
        var room = await f.CreateSharedRoomAsync(admin, "Engineering", [admin, member], ["jules", "sage"]);
        var thread = await f.StartThreadAsync(admin, room, "Build");

        var julesTurn = await f.WriteAsync(thread, admin, [admin, member], "shared.txt", "by jules", agent: "jules");
        await f.SettleAsync(thread, julesTurn);
        var sageTurn = await f.WriteAsync(thread, member, [admin, member], "shared.txt", "by sage", agent: "sage");
        await f.SettleAsync(thread, sageTurn);

        var julesKey = WorkspaceKey.ForRoom(room, "jules");
        var sageKey = WorkspaceKey.ForRoom(room, "sage");
        f.Sandbox.Files[julesKey]["shared.txt"].ShouldBe("by jules");
        f.Sandbox.Files[sageKey]["shared.txt"].ShouldBe("by sage");

        var workspacesResp = await f.Host.Scenario(s => { s.AsPerson(admin); s.Get.Url($"/api/threads/{thread}/workspaces"); s.StatusCodeShouldBe(200); });
        var views = JsonSerializer.Deserialize<List<ThreadWorkspaceView>>(await workspacesResp.ReadAsTextAsync(), WebJson)!;
        views.Count.ShouldBe(2);
        views.Select(v => v.Agent).ShouldBe(["sage", "jules"]);
        views.Select(v => v.Group).Distinct().Count().ShouldBe(2);

        // Undoing Jules's earlier turn touches only Jules's workspace and never cascades into Sage's later turn.
        var (status, _) = await f.UndoAsync(admin, thread, julesTurn);
        status.ShouldBe(204);
        f.Sandbox.Restores.ShouldBe([(julesKey, CheckpointId.ForTurn(julesTurn))]);

        var (_, points) = await f.ListCheckpointsAsync(admin, thread);
        points.Single(p => p.TurnId == julesTurn).Undone.ShouldBeTrue();
        points.Single(p => p.TurnId == sageTurn).Undone.ShouldBeFalse();
    }

    [Fact]
    public async Task removing_an_agent_stops_its_workspace_and_room_delete_cleans_current_and_former_agents()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        await f.CreateAgentAsync(admin, "jules", provider: "echo", displayName: "Jules", tools: CheckpointTestData.Tools);
        await f.CreateAgentAsync(admin, "sage", provider: "echo", displayName: "Sage", tools: CheckpointTestData.Tools);
        var room = await f.CreateSharedRoomAsync(admin, "Engineering", [admin, member], ["jules", "sage"]);

        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Put.Json(new[] { "jules" }).ToUrl($"/api/rooms/{room}/agents");
                s.StatusCodeShouldBe(204);
            });
        }));

        f.Sandbox.Stopped.ShouldBe([WorkspaceKey.ForRoom(room, "sage")]);

        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(admin);
                s.Delete.Url($"/api/rooms/{room}");
                s.StatusCodeShouldBe(202);
            });
        }));

        f.Sandbox.DeletedWorkspaces.ShouldBe([WorkspaceKey.ForRoom(room, "jules"), WorkspaceKey.ForRoom(room, "sage")], ignoreOrder: true);
    }

    [Fact]
    public async Task multi_agent_room_loss_sums_usage_and_download_zips_each_agent_separately()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        await f.CreateAgentAsync(admin, "jules", provider: "echo", displayName: "Jules");
        await f.CreateAgentAsync(admin, "sage", provider: "echo", displayName: "Sage");
        var room = await f.CreateSharedRoomAsync(admin, "Engineering", [admin, member], ["jules", "sage"]);

        var julesKey = WorkspaceKey.ForRoom(room, "jules");
        var sageKey = WorkspaceKey.ForRoom(room, "sage");
        f.Sandbox.Usage[julesKey] = new WorkspaceUsage(4, 1_200, false);
        f.Sandbox.Usage[sageKey] = new WorkspaceUsage(3, 800, false);
        byte[] julesZip = [1, 2, 3, 4];
        byte[] sageZip = [5, 6, 7, 8, 9];
        f.Sandbox.Zips[julesKey] = julesZip;
        f.Sandbox.Zips[sageKey] = sageZip;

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
        entries.Keys.Order(StringComparer.Ordinal).ShouldBe(["workspaces/jules.zip", "workspaces/sage.zip"]);
        entries["workspaces/jules.zip"].ShouldBe(julesZip);
        entries["workspaces/sage.zip"].ShouldBe(sageZip);
    }
}
