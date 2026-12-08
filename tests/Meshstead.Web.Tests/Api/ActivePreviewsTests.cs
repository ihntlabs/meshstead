using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Preview;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class ActivePreviewsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task active_previews_lists_only_running_caller_workspaces_without_leaking_keys()
    {
        var fam = await f.FamilyAsync();
        var sharedKey = WorkspaceKey.ForRoom(fam.G);
        var privateKey = Workspaces.TryOfPrivateRoom([fam.Jeff], ["jules"])!.Key;
        var gusPrivateKey = Workspaces.TryOfPrivateRoom([fam.Gus], ["jules"])!.Key;

        f.Sandbox.ListeningPorts[sharedKey] = new ListeningPorts([5173, 3000], Running: true);
        f.Sandbox.ListeningPorts[privateKey] = new ListeningPorts([], Running: true);
        f.Sandbox.ListeningPorts[gusPrivateKey] = new ListeningPorts([8080], Running: true);

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/previews/active");
            s.StatusCodeShouldBe(200);
        });
        var body = await res.ReadAsTextAsync();
        body.ShouldNotContain(sharedKey);
        body.ShouldNotContain(gusPrivateKey);

        var list = (await res.ReadAsJsonAsync<List<ActivePreviewView>>())!;
        var item = list.ShouldHaveSingleItem();
        item.RoomId.ShouldBe(fam.G);
        item.Ports.ShouldBe([5173, 3000]);
    }

    [Fact]
    public async Task stop_preview_stops_workspace_revokes_sessions_cancels_watches_and_refuses_outsiders()
    {
        var fam = await f.FamilyAsync();
        var sharedKey = WorkspaceKey.ForRoom(fam.G);
        var orgId = (await f.Query().LoadAsync<Person>(fam.Jeff))!.OrgId;
        var workspace = new Workspace(sharedKey, Scope.Room(new RoomId(fam.G)));

        var sessions = f.Host.Services.GetRequiredService<PreviewSessionStore>();
        var ticket = sessions.IssueTicket(new PersonId(fam.Amanda), new OrgId(orgId), new RoomId(fam.G), fam.GThread, workspace, 5173);
        var session = sessions.RedeemTicket(ticket.Token, ticket.Slug).ShouldNotBeNull();

        var started = await f.Sandbox.StartProcessAsync(sharedKey, new StartProcessRequest("pnpm dev", "vite"), CancellationToken.None);
        var watch = new BackgroundProcessWatch
        {
            Id = BackgroundProcessWatch.IdFor(sharedKey, started.Process.Id),
            ProcessId = started.Process.Id,
            WorkspaceKey = sharedKey,
            Name = "vite",
            CommandSummary = "pnpm dev",
            OrgId = orgId,
            RoomId = fam.G,
            ThreadId = fam.GThread,
            AgentId = "jules",
            SpeakerId = fam.Amanda,
            StartedAt = DateTimeOffset.UtcNow,
            Status = BackgroundProcessWatchStatus.Watching,
        };
        await using (var s = f.Host.Services.GetRequiredService<Marten.IDocumentStore>().LightweightSession())
        {
            s.Store(watch);
            await s.SaveChangesAsync();
        }

        // Outsider cannot stop.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Gus);
            s.Post.Json(new StopPreviewRequest(fam.G)).ToUrl("/api/previews/stop");
            s.StatusCodeShouldBe(404);
        });

        // Room member can stop.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new StopPreviewRequest(fam.G)).ToUrl("/api/previews/stop");
            s.StatusCodeShouldBe(204);
        });

        f.Sandbox.Stopped.ShouldContain(sharedKey);
        sessions.TryGetSession(session.Id, session.Slug).ShouldBeNull();

        var listedProcs = await f.Sandbox.ListProcessesAsync(sharedKey, CancellationToken.None);
        listedProcs.Processes.Single(p => p.Id == started.Process.Id).Status.ShouldBe(BackgroundProcessStatuses.Exited);

        await using var q = f.Query();
        var updatedWatch = await q.LoadAsync<BackgroundProcessWatch>(watch.Id);
        updatedWatch!.Status.ShouldBe(BackgroundProcessWatchStatus.Cancelled);
    }

    [Fact]
    public async Task stop_background_process_enforces_author_or_admin_and_kills_process()
    {
        var fam = await f.FamilyAsync();
        var sharedKey = WorkspaceKey.ForRoom(fam.G);
        var orgId = (await f.Query().LoadAsync<Person>(fam.Jeff))!.OrgId;

        var started = await f.Sandbox.StartProcessAsync(sharedKey, new StartProcessRequest("pnpm dev", "vite"), CancellationToken.None);
        var watch = new BackgroundProcessWatch
        {
            Id = BackgroundProcessWatch.IdFor(sharedKey, started.Process.Id),
            ProcessId = started.Process.Id,
            WorkspaceKey = sharedKey,
            Name = "vite",
            CommandSummary = "pnpm dev",
            OrgId = orgId,
            RoomId = fam.G,
            ThreadId = fam.GThread,
            AgentId = "jules",
            SpeakerId = fam.Jeff,
            StartedAt = DateTimeOffset.UtcNow,
            Status = BackgroundProcessWatchStatus.Watching,
        };
        await using (var s = f.Host.Services.GetRequiredService<Marten.IDocumentStore>().LightweightSession())
        {
            s.Store(watch);
            await s.SaveChangesAsync();
        }

        // Non-speaker non-admin member gets 403.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Url($"/api/threads/{fam.GThread}/processes/{started.Process.Id}/stop");
            s.StatusCodeShouldBe(403);
        });

        // Outsider gets 404.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Gus);
            s.Post.Url($"/api/threads/{fam.GThread}/processes/{started.Process.Id}/stop");
            s.StatusCodeShouldBe(404);
        });

        // Speaker (or Admin) stops it (204).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/threads/{fam.GThread}/processes/{started.Process.Id}/stop");
            s.StatusCodeShouldBe(204);
        });

        var listedProcs = await f.Sandbox.ListProcessesAsync(sharedKey, CancellationToken.None);
        listedProcs.Processes.Single(p => p.Id == started.Process.Id).Status.ShouldBe(BackgroundProcessStatuses.Exited);

        await using var q = f.Query();
        var updatedWatch = await q.LoadAsync<BackgroundProcessWatch>(watch.Id);
        updatedWatch!.Status.ShouldBe(BackgroundProcessWatchStatus.Cancelled);
    }
}
