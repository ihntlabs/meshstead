using System.Text.Json;
using Marten;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests;

/// <summary>One change on the card: its kind, its size (null for a folder or a link), and the path.</summary>
public sealed record ShownChange(string Path, long? Size, ManifestChangeKind Kind);

/// <summary>One checkpoint as <c>GET /api/threads/{id}/checkpoints</c> shows it.</summary>
public sealed record ShownCheckpoint(Guid TurnId, string Agent, bool Undone, bool CanUndo, bool CanRedo, List<ShownAlso> AlsoUndoes, int OtherChanges,
    string? WhyNot, bool ChangedFiles, List<ShownChange> Changes, int ChangeCount, string? Group = null);

public sealed record ShownAlso(Guid TurnId, string Person, string Agent);

/// <summary>
/// Changes to workspaces made the way the agent module makes them (<see cref="ExecuteTool"/> straight to the host), and
/// the checkpoint endpoints called as a person. A turn's id is the test's own: it has no <see cref="TurnRecord"/> unless a
/// test stores one, so it is never "still running" unless a test says so.
/// </summary>
public static class CheckpointTestData
{
    public static readonly string[] Tools = ["terminal", "write_file", "read_file", "list_files"];

    public static Task<Family> CheckpointFamilyAsync(this MeshsteadFixture f) => f.FamilyAsync(provider: "fake", tools: Tools);

    public static string RoomKey(Guid room, string agent = "jules") => WorkspaceKey.ForRoom(room, agent);
    public static string PersonKey(Guid person) => WorkspaceKey.ForPerson(person, "jules");

    /// <summary>Runs <paramref name="tool"/> for <paramref name="speaker"/>'s turn in the thread, speaking to <paramref name="audience"/> as <paramref name="agent"/>.</summary>
    public static async Task<ToolExecuted> CallAsync(this MeshsteadFixture f, Guid thread, Guid speaker, Guid[] audience, Guid turn,
        string tool, string args, string callId = "c1", string agent = "jules")
    {
        Guid org, room;
        await using (var q = f.Query())
        {
            var t = (await q.LoadAsync<ConversationThread>(thread))!;
            (org, room) = (t.OrgId, t.RoomId);
        }
        var cmd = new ExecuteTool(thread, turn, 1, new ToolCall(callId, tool, args),
            new TurnContextWire(org, room, thread, speaker, [.. audience], agent, turn),
            DateTimeOffset.UtcNow.AddMinutes(1), BudgetSeconds: 210);
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(cmd);
        return tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages())
            .Where(m => m is ToolExecuted or ToolApprovalNeeded).Distinct().ShouldHaveSingleItem().ShouldBeOfType<ToolExecuted>();
    }

    /// <summary><paramref name="speaker"/>'s turn writes <paramref name="path"/>; the call must succeed.</summary>
    public static async Task<Guid> WriteAsync(this MeshsteadFixture f, Guid thread, Guid speaker, Guid[] audience, string path, string text,
        Guid? turn = null, string callId = "c1", string agent = "jules")
    {
        var id = turn ?? Guid.NewGuid();
        var reply = await f.CallAsync(thread, speaker, audience, id, "write_file",
            JsonSerializer.Serialize(new { path, content = text }), callId, agent);
        reply.Outcome.ShouldBe(ToolOutcome.Succeeded, reply.Content);
        return id;
    }

    /// <summary>The turn has ended: its files are measured, as <see cref="SettleCheckpoint"/> from the turn's last write has them.</summary>
    public static async Task SettleAsync(this MeshsteadFixture f, Guid thread, Guid turn) =>
        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(new SettleCheckpoint(thread, turn));

    public static async Task<WorkspaceCheckpoint?> CheckpointAsync(this MeshsteadFixture f, Guid turn)
    {
        await using var q = f.Query();
        return await q.LoadAsync<WorkspaceCheckpoint>(CheckpointId.ForTurn(turn));
    }

    public static async Task<IReadOnlyList<WorkspaceCheckpoint>> CheckpointsAsync(this MeshsteadFixture f)
    {
        await using var q = f.Query();
        return await q.Query<WorkspaceCheckpoint>().ToListAsync();
    }

    /// <summary>Stores a turn record in <paramref name="status"/>, as a turn that is still going has.</summary>
    public static async Task TurnInAsync(this MeshsteadFixture f, Guid thread, Guid turn, TurnStatus status)
    {
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(new TurnRecord { Id = turn, ThreadId = thread, Agent = "jules", Status = status });
        await session.SaveChangesAsync();
    }

    public static async Task<(int Status, List<ShownCheckpoint> Checkpoints)> ListCheckpointsAsync(this MeshsteadFixture f, Guid person, Guid thread)
    {
        var (status, raw) = await f.ListCheckpointsRawAsync(person, thread);
        if (status != 200) return (status, []);
        return (status, JsonSerializer.Deserialize<List<ShownCheckpoint>>(raw, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } })!);
    }

    /// <summary>The list exactly as sent: for checking what it does not say.</summary>
    public static async Task<(int Status, string Body)> ListCheckpointsRawAsync(this MeshsteadFixture f, Guid person, Guid thread)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url($"/api/threads/{thread}/checkpoints"); s.IgnoreStatusCode(); });
        return (r.Context.Response.StatusCode, await r.ReadAsTextAsync());
    }

    /// <summary>
    /// Holds <paramref name="workspace"/>'s checkpoint lock while <paramref name="requests"/> start, until all of them are
    /// waiting for it; then runs <paramref name="meanwhile"/> and lets them go. Returns their answers.
    /// </summary>
    public static async Task<(int Status, string? Title)[]> WhileTheyWaitAsync(this MeshsteadFixture f, string workspace,
        Func<Task> meanwhile, params Func<Task<(int Status, string? Title)>>[] requests)
    {
        var locks = f.Host.Services.GetRequiredService<CheckpointLocks>();
        Task<(int Status, string? Title)>[] started;
        await using (await locks.EnterAsync(workspace, CancellationToken.None))
        {
            started = requests.Select(r => Task.Run(r)).ToArray();
            var until = DateTime.UtcNow.AddSeconds(20);
            while (locks.Waiting(workspace) < requests.Length)
            {
                if (DateTime.UtcNow > until) throw new TimeoutException("The requests never reached the workspace's lock.");
                await Task.Delay(10);
            }
            await meanwhile();
        }
        return await Task.WhenAll(started);
    }

    public static Task<(int Status, string? Title)> UndoAsync(this MeshsteadFixture f, Guid person, Guid thread, Guid turn) =>
        f.PostCheckpointAsync(person, $"/api/threads/{thread}/checkpoints/{turn}/undo");

    public static Task<(int Status, string? Title)> RedoAsync(this MeshsteadFixture f, Guid person, Guid thread, Guid turn) =>
        f.PostCheckpointAsync(person, $"/api/threads/{thread}/checkpoints/{turn}/redo");

    private static async Task<(int Status, string? Title)> PostCheckpointAsync(this MeshsteadFixture f, Guid person, string url)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Url(url); s.IgnoreStatusCode(); });
        var status = r.Context.Response.StatusCode;
        var body = await r.ReadAsTextAsync();
        // A problem has a JSON body; an unhandled error in the test host answers with its plain-text error page.
        if (!body.TrimStart().StartsWith('{')) return (status, null);
        using var json = JsonDocument.Parse(body);
        return (status, json.RootElement.TryGetProperty("title", out var title) ? title.GetString() : null);
    }
}
