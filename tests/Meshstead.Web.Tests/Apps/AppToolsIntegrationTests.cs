using System.Reflection;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.Apps;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Meshstead.Web.Tests.Apps;

[Collection("meshstead")]
public class AppToolsIntegrationTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class FreshOrgSnapshotSource(IDocumentStore store) : IOrgSnapshotSource
    {
        public async Task<OrgSnapshot> GetAsync(OrgId orgId, CancellationToken ct)
        {
            await using var query = store.QuerySession();
            return await new MartenOrgSnapshotSource(query).GetAsync(orgId, ct);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    private sealed class FakeKnownSecrets(IReadOnlyList<string> values) : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) => Task.FromResult(values);
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class FakeSandboxClient
    {
        public Func<string, string, long, SandboxExport?>? OnExport { get; set; }

        public ISandboxClient Create()
        {
            var proxy = DispatchProxy.Create<ISandboxClient, SandboxProxy>();
            ((SandboxProxy)(object)proxy).Owner = this;
            return proxy;
        }

        private class SandboxProxy : DispatchProxy
        {
            public FakeSandboxClient Owner { get; set; } = null!;

            protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
            {
                nameof(ISandboxClient.ExportAsync) => Task.FromResult(
                    Owner.OnExport?.Invoke((string)args![0]!, (string)args[1]!, (long)args[2]!)),
                _ => throw new NotSupportedException($"Unexpected ISandboxClient call: {method?.Name}"),
            };
        }
    }

    private sealed record SeededWorld(
        OrgId OrgId,
        PersonId Admin,
        PersonId Owner,
        PersonId GroupMember,
        PersonId Outsider,
        Guid GroupId,
        RoomId PrivateRoom,
        RoomId SharedRoom,
        ThreadId Thread,
        FixedClock Clock,
        FakeSandboxClient Sandbox,
        IArtifactFileStore Files,
        ServiceProvider Services);

    private async Task<SeededWorld> SeedAsync(params string[] secrets)
    {
        var admin = new PersonId((await f.SetupOrgAsync("Admin")).PersonId);
        var owner = new PersonId((await f.AddPersonAsync(admin.Value, "Owner")).PersonId);
        var groupMember = new PersonId((await f.AddPersonAsync(admin.Value, "Member")).PersonId);
        var outsider = new PersonId((await f.AddPersonAsync(admin.Value, "Outsider")).PersonId);

        Guid orgId;
        var groupId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            orgId = (await s.LoadAsync<Person>(admin.Value))!.OrgId;
            s.Store(new OrgGroup
            {
                Id = groupId,
                OrgId = orgId,
                Name = "Garden Crew",
                Slug = "garden-crew",
                Members = [owner.Value, groupMember.Value],
                CreatedAt = now,
                UpdatedAt = now,
            });
            await s.SaveChangesAsync();
        }

        var clock = new FixedClock(now);
        var sandbox = new FakeSandboxClient();
        var files = f.Host.Services.GetRequiredService<IArtifactFileStore>();

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddSingleton<TimeProvider>(clock);
        sc.AddSingleton(f.Host.DocumentStore());
        sc.AddSingleton<IOrgSnapshotSource>(_ => new FreshOrgSnapshotSource(f.Host.DocumentStore()));
        sc.AddSingleton(files);
        sc.AddSingleton(sandbox.Create());
        if (secrets.Length > 0)
            sc.AddSingleton<IKnownSecrets>(new FakeKnownSecrets(secrets));

        return new SeededWorld(
            new OrgId(orgId),
            admin,
            owner,
            groupMember,
            outsider,
            groupId,
            new RoomId(Guid.NewGuid()),
            new RoomId(Guid.NewGuid()),
            new ThreadId(Guid.NewGuid()),
            clock,
            sandbox,
            files,
            sc.BuildServiceProvider());
    }

    private static TurnContext Ctx(
        SeededWorld w,
        PersonId speaker,
        PersonId[]? audience = null,
        RoomId? room = null,
        IReadOnlyList<Initiator>? initiatedBy = null) => new(
            w.OrgId,
            room ?? (audience is { Length: > 1 } ? w.SharedRoom : w.PrivateRoom),
            w.Thread,
            speaker,
            (audience ?? [speaker]).ToHashSet(),
            new AgentId("helper"),
            null,
            initiatedBy ?? [new Initiator(InitiatorKind.Person, speaker.ToString())],
            new TurnId(Guid.NewGuid()));

    private static ToolCall Call(string tool, object args) =>
        new("call-1", tool, JsonSerializer.Serialize(args));

    [Fact]
    public async Task app_publish_inline_scrubs_secrets_and_prunes_past_ten_versions()
    {
        const string secret = "sk-super-secret-value-1234567890";
        var w = await SeedAsync(secret);
        var tool = new AppPublishTool(w.Clock);

        var res1 = await tool.InvokeAsync(
            Call(AppPublishTool.Name, new
            {
                name = "Garden Planner",
                description = "Track beds",
                icon = "sprout",
                scope = "personal",
                summary = "Initial",
                html = $"<!doctype html><html><body>token={secret}</body></html>",
            }),
            Ctx(w, w.Owner),
            w.Services,
            CancellationToken.None);

        res1.Outcome.ShouldBe(ToolOutcome.Succeeded);
        res1.Visibility.Scope.ShouldBe(Scope.Person(w.Owner));
        res1.Content.ShouldContain("garden-planner");
        res1.Content.ShouldContain("v1");
        res1.Content.ShouldContain("personal");
        res1.Content.ShouldContain("scrubbed");

        await using var q1 = f.Query();
        var app = await q1.Query<MeshsteadApp>().Where(a => a.OrgId == w.OrgId.Value && a.Slug == "garden-planner").SingleAsync();
        res1.Content.ShouldContain($"/apps/{app.Id}");

        await using (var stream = await w.Files.OpenReadAsync(app.Id, app.CurrentArtifactId, CancellationToken.None))
        {
            stream.ShouldNotBeNull();
            using var sr = new StreamReader(stream, Encoding.UTF8);
            (await sr.ReadToEndAsync()).ShouldNotContain(secret);
        }

        var v1ArtifactId = app.CurrentArtifactId;

        for (var i = 2; i <= 11; i++)
        {
            w.Clock.Current = w.Clock.Current.AddMinutes(1);
            var update = await tool.InvokeAsync(
                Call(AppPublishTool.Name, new
                {
                    name = "Garden Planner",
                    slug = "garden-planner",
                    scope = "personal",
                    summary = $"v{i}",
                    html = $"<!doctype html><html><body>version {i}</body></html>",
                }),
                Ctx(w, w.Owner),
                w.Services,
                CancellationToken.None);
            update.Outcome.ShouldBe(ToolOutcome.Succeeded);
        }

        await using var q2 = f.Query();
        var reloaded = await q2.LoadAsync<MeshsteadApp>(app.Id);
        reloaded.ShouldNotBeNull();
        reloaded.CurrentVersion.ShouldBe(11);
        reloaded.Versions.Count.ShouldBe(AppBundleLimits.MaxVersionsKept);
        reloaded.Versions.Min(v => v.Version).ShouldBe(2);
        reloaded.Versions.Max(v => v.Version).ShouldBe(11);

        (await w.Files.OpenReadAsync(app.Id, v1ArtifactId, CancellationToken.None)).ShouldBeNull();
        (await w.Files.OpenReadAsync(app.Id, reloaded.CurrentArtifactId, CancellationToken.None)).ShouldNotBeNull();
    }

    [Fact]
    public async Task app_publish_from_workspace_path_uses_exact_length_stream_and_enforces_scopes()
    {
        var w = await SeedAsync();
        var tool = new AppPublishTool(w.Clock);
        var html = "<!doctype html><html><body><h1>From workspace</h1></body></html>";
        var bytes = Encoding.UTF8.GetBytes(html);

        w.Sandbox.OnExport = (_, path, _) =>
            path == "apps/demo.html"
                ? new SandboxExport(new MemoryStream(bytes), bytes.Length, NoopDisposable.Instance)
                : null;

        var ok = await tool.InvokeAsync(
            Call(AppPublishTool.Name, new
            {
                name = "Demo App",
                scope = "everyone",
                path = "apps/demo.html",
            }),
            Ctx(w, w.Owner),
            w.Services,
            CancellationToken.None);
        ok.Outcome.ShouldBe(ToolOutcome.Succeeded);

        // Truncated stream must fail cleanly.
        w.Sandbox.OnExport = (_, _, _) => new SandboxExport(new MemoryStream(bytes), bytes.Length + 100, NoopDisposable.Instance);
        var truncated = await tool.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "Truncated", scope = "personal", path = "apps/bad.html" }),
            Ctx(w, w.Owner),
            w.Services,
            CancellationToken.None);
        truncated.Outcome.ShouldBe(ToolOutcome.Failed);

        // Missing file fails cleanly.
        w.Sandbox.OnExport = (_, _, _) => null;
        var missing = await tool.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "Missing", scope = "personal", path = "apps/missing.html" }),
            Ctx(w, w.Owner),
            w.Services,
            CancellationToken.None);
        missing.Outcome.ShouldBe(ToolOutcome.Failed);
        missing.Content.ShouldContain("no file");

        // Non-existent OrgGroup rejected.
        var badGroup = await tool.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "Bad Group", scope = "group", groupIds = new[] { Guid.NewGuid() }, html }),
            Ctx(w, w.Owner),
            w.Services,
            CancellationToken.None);
        badGroup.Outcome.ShouldBe(ToolOutcome.Failed);

        // Outsider cannot publish to GroupA.
        var outsiderGroup = await tool.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "Sneaky", scope = "group", groupIds = new[] { w.GroupId }, html }),
            Ctx(w, w.Outsider),
            w.Services,
            CancellationToken.None);
        outsiderGroup.Outcome.ShouldBe(ToolOutcome.Failed);

        // Group member publishes to GroupA.
        var groupOk = await tool.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "Crew Board", scope = "group", groupIds = new[] { w.GroupId }, html }),
            Ctx(w, w.GroupMember),
            w.Services,
            CancellationToken.None);
        groupOk.Outcome.ShouldBe(ToolOutcome.Succeeded);

        // Non-owner member cannot overwrite Crew Board.
        var overwrite = await tool.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "Crew Board", slug = "crew-board", scope = "group", groupIds = new[] { w.GroupId }, html }),
            Ctx(w, w.Owner),
            w.Services,
            CancellationToken.None);
        overwrite.Outcome.ShouldBe(ToolOutcome.Failed);

        // Personal app cannot be updated from a shared room with another person.
        (await tool.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "Private Calc", scope = "personal", html }),
            Ctx(w, w.Owner),
            w.Services,
            CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Succeeded);

        var sharedUpdate = await tool.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "Private Calc", slug = "private-calc", scope = "personal", html }),
            Ctx(w, w.Owner, audience: [w.Owner, w.Outsider], room: w.SharedRoom),
            w.Services,
            CancellationToken.None);
        sharedUpdate.Outcome.ShouldBe(ToolOutcome.Failed);

        // Unattended job cannot publish.
        var jobPublish = await tool.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "Job App", scope = "everyone", html }),
            Ctx(w, w.Owner, initiatedBy: [new Initiator(InitiatorKind.Job, Guid.NewGuid().ToString())]),
            w.Services,
            CancellationToken.None);
        jobPublish.Outcome.ShouldBe(ToolOutcome.Failed);
    }

    [Fact]
    public async Task app_list_read_state_and_write_state_enforce_visibility_caps_and_job_writes()
    {
        var w = await SeedAsync();
        var publish = new AppPublishTool(w.Clock);
        var list = new AppListTool();
        var readState = new AppReadStateTool();
        var writeState = new AppWriteStateTool(w.Clock);
        var html = "<!doctype html><html><body>dashboard</body></html>";

        (await publish.InvokeAsync(Call(AppPublishTool.Name, new { name = "My App", scope = "personal", html }), Ctx(w, w.Owner), w.Services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Succeeded);
        (await publish.InvokeAsync(Call(AppPublishTool.Name, new { name = "Group App", scope = "group", groupIds = new[] { w.GroupId }, html }), Ctx(w, w.Owner), w.Services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Succeeded);
        (await publish.InvokeAsync(Call(AppPublishTool.Name, new { name = "Org App", scope = "everyone", html }), Ctx(w, w.Owner), w.Services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Succeeded);

        // Owner alone sees all 3.
        var ownerList = await list.InvokeAsync(Call(AppListTool.Name, new { }), Ctx(w, w.Owner), w.Services, CancellationToken.None);
        using (var doc = JsonDocument.Parse(ownerList.Content))
            doc.RootElement.GetProperty("count").GetInt32().ShouldBe(3);

        // Shared room with Owner + GroupMember sees Group + Org (not Personal).
        var pairList = await list.InvokeAsync(Call(AppListTool.Name, new { }), Ctx(w, w.Owner, audience: [w.Owner, w.GroupMember]), w.Services, CancellationToken.None);
        using (var doc = JsonDocument.Parse(pairList.Content))
        {
            doc.RootElement.GetProperty("count").GetInt32().ShouldBe(2);
            var slugs = doc.RootElement.GetProperty("apps").EnumerateArray().Select(e => e.GetProperty("slug").GetString()).ToList();
            slugs.ShouldNotContain("my-app");
            slugs.ShouldContain("group-app");
            slugs.ShouldContain("org-app");
        }

        // Outsider cannot read Personal app state.
        (await readState.InvokeAsync(
            Call(AppReadStateTool.Name, new { app = "my-app" }),
            Ctx(w, w.Outsider),
            w.Services,
            CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);

        // Scheduled job CAN write state on Org App.
        var jobWrite = await writeState.InvokeAsync(
            Call(AppWriteStateTool.Name, new { app = "org-app", key = "status.summary", value = new { ok = true, hosts = 4 } }),
            Ctx(w, w.Owner, initiatedBy: [new Initiator(InitiatorKind.Job, Guid.NewGuid().ToString())]),
            w.Services,
            CancellationToken.None);
        jobWrite.Outcome.ShouldBe(ToolOutcome.Succeeded);

        // Read single key (found & missing).
        var single = await readState.InvokeAsync(
            Call(AppReadStateTool.Name, new { app = "org-app", key = "status.summary" }),
            Ctx(w, w.Outsider),
            w.Services,
            CancellationToken.None);
        single.Outcome.ShouldBe(ToolOutcome.Succeeded);
        using (var doc = JsonDocument.Parse(single.Content))
        {
            doc.RootElement.GetProperty("found").GetBoolean().ShouldBeTrue();
            doc.RootElement.GetProperty("value").GetProperty("hosts").GetInt32().ShouldBe(4);
        }

        var missing = await readState.InvokeAsync(
            Call(AppReadStateTool.Name, new { app = "org-app", key = "missing_key" }),
            Ctx(w, w.Outsider),
            w.Services,
            CancellationToken.None);
        missing.Outcome.ShouldBe(ToolOutcome.Succeeded);
        using (var doc = JsonDocument.Parse(missing.Content))
            doc.RootElement.GetProperty("found").GetBoolean().ShouldBeFalse();

        // Fill up to 200 keys -> update existing succeeds, 201st fails.
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var orgApp = await s.Query<MeshsteadApp>().Where(a => a.OrgId == w.OrgId.Value && a.Slug == "org-app").SingleAsync();
            for (var i = 1; i < AppStateDocument.MaxKeysPerApp; i++)
            {
                s.Store(new AppStateDocument
                {
                    Id = Guid.NewGuid(),
                    OrgId = w.OrgId.Value,
                    AppId = orgApp.Id,
                    Key = $"k_{i}",
                    ValueJson = "1",
                    UpdatedBy = w.Owner.Value,
                    UpdatedAt = w.Clock.Current,
                });
            }
            await s.SaveChangesAsync();
        }

        (await writeState.InvokeAsync(
            Call(AppWriteStateTool.Name, new { app = "org-app", key = "status.summary", value = new { ok = false, hosts = 3 } }),
            Ctx(w, w.Owner),
            w.Services,
            CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Succeeded);

        var overflow = await writeState.InvokeAsync(
            Call(AppWriteStateTool.Name, new { app = "org-app", key = "overflow", value = 1 }),
            Ctx(w, w.Owner),
            w.Services,
            CancellationToken.None);
        overflow.Outcome.ShouldBe(ToolOutcome.Failed);
        overflow.Content.ShouldContain("200");

        // Delete existing key succeeds.
        var deleted = await writeState.InvokeAsync(
            Call(AppWriteStateTool.Name, new { app = "org-app", key = "status.summary", delete = true }),
            Ctx(w, w.Owner),
            w.Services,
            CancellationToken.None);
        deleted.Outcome.ShouldBe(ToolOutcome.Succeeded);
        using (var doc = JsonDocument.Parse(deleted.Content))
            doc.RootElement.GetProperty("deleted").GetBoolean().ShouldBeTrue();
    }
}
