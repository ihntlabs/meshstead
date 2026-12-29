using System.Reflection;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.Apps;
using Meshstead.Turns;
using Meshstead.UiCards;
using Meshstead.Web.Admin;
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
        var sqlite = f.Host.Services.GetRequiredService<AppSqliteService>();

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddSingleton<TimeProvider>(clock);
        sc.AddSingleton(f.Host.DocumentStore());
        sc.AddSingleton<IOrgSnapshotSource>(_ => new FreshOrgSnapshotSource(f.Host.DocumentStore()));
        sc.AddSingleton(files);
        sc.AddSingleton(new ArtifactSettings());
        sc.AddSingleton(sqlite);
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
        res1.Content.ShouldContain($"[Garden Planner](/apps/{app.Id})");

        // Launch card output emitted and accepted by ToolOutputChecks.
        var cardOut = res1.Outputs.OfType<UiCardOutput>().ShouldHaveSingleItem();
        cardOut.Untrusted.ShouldBeFalse();
        var parsedCard = UiCardPartData.TryParse(cardOut.Json);
        parsedCard.ShouldNotBeNull();
        parsedCard.CardKey.ShouldBe("app-publish:garden-planner");
        parsedCard.Title.ShouldBe("Published Garden Planner");
        parsedCard.Badge.ShouldBe("v1");
        parsedCard.Tone.ShouldBe("success");
        parsedCard.Blocks.OfType<UiCardKeyValueBlock>().ShouldHaveSingleItem().Items
            .Select(i => i.Label).ShouldBe(["Slug", "Sharing", "Bundle"]);
        var openAction = parsedCard.Actions!.OfType<UiCardOpenUrlAction>().ShouldHaveSingleItem();
        openAction.Label.ShouldBe("Open App");
        openAction.Url.ShouldBe($"/apps/{app.Id}");
        openAction.Style.ShouldBe("primary");

        var turnCtx = Ctx(w, w.Owner);
        var execCmd = new ExecuteTool(turnCtx.Thread.Value, turnCtx.Turn.Value, 1,
            new ToolCall("c1", AppPublishTool.Name, "{}"), TurnContextWire.From(turnCtx), DateTimeOffset.UtcNow.AddMinutes(1));
        var checkRes = await ToolOutputChecks.CheckAsync(
            res1.Outputs,
            execCmd,
            tool.Definition,
            w.Services,
            (_, _) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal)),
            CancellationToken.None);
        checkRes.Parts.ShouldHaveSingleItem().Kind.ShouldBe(TurnPartKinds.UiCard);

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

    [Fact]
    public async Task app_publish_inlines_multi_file_workspace_and_app_list_exposes_source_workspace_path()
    {
        var w = await SeedAsync();
        var publish = new AppPublishTool(w.Clock);
        var list = new AppListTool();
        var tinyPng = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

        var files = new Dictionary<string, byte[]>
        {
            ["garden-app/index.html"] = Encoding.UTF8.GetBytes("""
                <!doctype html>
                <html><head><link href="./style.css" rel="stylesheet"></head>
                <body><img src="./logo.png" alt="Logo"><script type="module" src="./app.js"></script></body></html>
                """),
            ["garden-app/style.css"] = Encoding.UTF8.GetBytes("body { margin: 0; }"),
            ["garden-app/app.js"] = Encoding.UTF8.GetBytes("export const x = '$& $1'; console.log('</script>');"),
            ["garden-app/logo.png"] = tinyPng,
        };

        w.Sandbox.OnExport = (_, path, _) =>
            files.TryGetValue(path, out var bytes)
                ? new SandboxExport(new MemoryStream(bytes), bytes.Length, NoopDisposable.Instance)
                : null;

        var res = await publish.InvokeAsync(
            Call(AppPublishTool.Name, new
            {
                name = "Garden Multi",
                scope = "personal",
                path = "garden-app/index.html",
            }),
            Ctx(w, w.Owner),
            w.Services,
            CancellationToken.None);

        res.Outcome.ShouldBe(ToolOutcome.Succeeded, res.Content);
        res.Content.ShouldContain("3 asset(s) inlined");

        await using var q = f.Query();
        var app = await q.Query<MeshsteadApp>().Where(a => a.OrgId == w.OrgId.Value && a.Slug == "garden-multi").SingleAsync();
        app.SourceWorkspacePath.ShouldBe("garden-app/index.html");

        await using (var stream = await w.Files.OpenReadAsync(app.Id, app.CurrentArtifactId, CancellationToken.None))
        {
            stream.ShouldNotBeNull();
            using var sr = new StreamReader(stream, Encoding.UTF8);
            var storedHtml = await sr.ReadToEndAsync();
            storedHtml.ShouldContain("<style>body { margin: 0; }</style>");
            storedHtml.ShouldContain("<script type=\"module\">export const x = '$& $1'; console.log('<\\/script>');</script>");
            storedHtml.ShouldContain("data:image/png;base64,");
        }

        var listed = await list.InvokeAsync(Call(AppListTool.Name, new { }), Ctx(w, w.Owner), w.Services, CancellationToken.None);
        using var doc = JsonDocument.Parse(listed.Content);
        var entry = doc.RootElement.GetProperty("apps").EnumerateArray().Single(e => e.GetProperty("slug").GetString() == "garden-multi");
        entry.GetProperty("source_workspace_path").GetString().ShouldBe("garden-app/index.html");
    }

    [Fact]
    public async Task app_sql_exec_and_query_enforce_visibility_secrets_and_scheduled_writes()
    {
        const string secret = "sk-sqlite-secret-do-not-store-12345";
        var w = await SeedAsync(secret);
        var publish = new AppPublishTool(w.Clock);
        var exec = new AppSqlExecTool();
        var query = new AppSqlQueryTool();
        var html = "<!doctype html><html><body>db app</body></html>";

        (await publish.InvokeAsync(Call(AppPublishTool.Name, new { name = "Personal DB", scope = "personal", html }), Ctx(w, w.Owner), w.Services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Succeeded);
        (await publish.InvokeAsync(Call(AppPublishTool.Name, new { name = "Org DB", scope = "everyone", html }), Ctx(w, w.Owner), w.Services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Succeeded);

        // Outsider cannot exec or query Personal DB.
        (await exec.InvokeAsync(
            Call(AppSqlExecTool.Name, new { app = "personal-db", sql = "CREATE TABLE t (id INTEGER PRIMARY KEY)" }),
            Ctx(w, w.Outsider), w.Services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);
        (await query.InvokeAsync(
            Call(AppSqlQueryTool.Name, new { app = "personal-db", sql = "SELECT 1" }),
            Ctx(w, w.Outsider), w.Services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);

        // Secret refusal in SQL and in params.
        (await exec.InvokeAsync(
            Call(AppSqlExecTool.Name, new { app = "org-db", sql = $"CREATE TABLE notes (body TEXT); INSERT INTO notes VALUES ('{secret}')" }),
            Ctx(w, w.Owner), w.Services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);
        (await exec.InvokeAsync(
            Call(AppSqlExecTool.Name, new { app = "org-db", sql = "INSERT INTO notes VALUES (?)", @params = new[] { secret } }),
            Ctx(w, w.Owner), w.Services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);

        // Create table + insert from scheduled Arrival Job on Org DB.
        var ddl = await exec.InvokeAsync(
            Call(AppSqlExecTool.Name, new
            {
                app = "org-db",
                sql = "CREATE TABLE crops (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, note TEXT); INSERT INTO crops (name, note) VALUES (?, ?);",
                @params = new object?[] { "Tomato", null },
            }),
            Ctx(w, w.Owner, initiatedBy: [new Initiator(InitiatorKind.Job, Guid.NewGuid().ToString())]),
            w.Services,
            CancellationToken.None);
        ddl.Outcome.ShouldBe(ToolOutcome.Succeeded, ddl.Content);
        using (var doc = JsonDocument.Parse(ddl.Content))
        {
            doc.RootElement.GetProperty("rowsAffected").GetInt32().ShouldBe(1);
            doc.RootElement.GetProperty("lastInsertRowId").GetInt64().ShouldBe(1);
        }

        // Read-only query returns columns, rows (preserving SQL NULL), rowCount, truncated.
        var select = await query.InvokeAsync(
            Call(AppSqlQueryTool.Name, new { app = "org-db", sql = "SELECT id, name, note FROM crops WHERE name = ?", @params = new[] { "Tomato" } }),
            Ctx(w, w.Outsider),
            w.Services,
            CancellationToken.None);
        select.Outcome.ShouldBe(ToolOutcome.Succeeded, select.Content);
        using (var doc = JsonDocument.Parse(select.Content))
        {
            doc.RootElement.GetProperty("slug").GetString().ShouldBe("org-db");
            doc.RootElement.GetProperty("rowCount").GetInt32().ShouldBe(1);
            doc.RootElement.GetProperty("truncated").GetBoolean().ShouldBeFalse();
            var cols = doc.RootElement.GetProperty("columns").EnumerateArray().Select(c => c.GetString()).ToList();
            cols.ShouldBe(["id", "name", "note"]);
            var row = doc.RootElement.GetProperty("rows")[0];
            row.GetProperty("name").GetString().ShouldBe("Tomato");
            row.GetProperty("note").ValueKind.ShouldBe(JsonValueKind.Null);
        }

        // app_sql_query refuses writes.
        (await query.InvokeAsync(
            Call(AppSqlQueryTool.Name, new { app = "org-db", sql = "DELETE FROM crops" }),
            Ctx(w, w.Owner), w.Services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);
    }

    [Fact]
    public async Task apps_tools_upgrade_v2_handles_v0_and_v1_orgs_without_overwriting_admin_removals()
    {
        OnboardingQuickstartEndpoint.StarterToolset.ShouldContain(AppToolNames.SqlQuery);
        OnboardingQuickstartEndpoint.StarterToolset.ShouldContain(AppToolNames.SqlExec);
        OnboardingQuickstartEndpoint.StarterToolset.ShouldContain(AppToolNames.GetBundle);

        var store = f.Host.DocumentStore();
        var orgV0 = Guid.NewGuid();
        var orgV1 = Guid.NewGuid();

        await using (var s = store.LightweightSession())
        {
            s.Store(new Organization { Id = orgV0, Name = "V0 Org", AppsToolsVersion = 0 });
            s.Store(new Organization { Id = orgV1, Name = "V1 Org", AppsToolsVersion = 1 });

            s.Store(new AgentDefinition { Id = "v0-writer", OrgId = orgV0, DisplayName = "W", Provider = "p", Model = "m", Runtime = AgentRuntimeKind.Native, Tools = ["write_file"] });
            s.Store(new AgentDefinition { Id = "v0-plain", OrgId = orgV0, DisplayName = "P", Provider = "p", Model = "m", Runtime = AgentRuntimeKind.Native, Tools = ["current_time"] });
            s.Store(new AgentDefinition { Id = "v1-has-apps", OrgId = orgV1, DisplayName = "H", Provider = "p", Model = "m", Runtime = AgentRuntimeKind.Native, Tools = [AppToolNames.Publish, AppToolNames.List] });
            s.Store(new AgentDefinition { Id = "v1-removed-apps", OrgId = orgV1, DisplayName = "R", Provider = "p", Model = "m", Runtime = AgentRuntimeKind.Native, Tools = ["write_file", RenderCardTool.Name] });
            await s.SaveChangesAsync();
        }

        var updated = await AppsToolsUpgrade.RunAsync(store, CancellationToken.None);
        updated.ShouldBe(2);

        await using (var q = store.QuerySession())
        {
            (await q.LoadAsync<Organization>(orgV0))!.AppsToolsVersion.ShouldBe(AppsToolsUpgrade.CurrentVersion);
            (await q.LoadAsync<Organization>(orgV1))!.AppsToolsVersion.ShouldBe(AppsToolsUpgrade.CurrentVersion);

            var v0Writer = (await q.LoadAsync<AgentDefinition>("v0-writer"))!;
            v0Writer.Tools.ShouldContain(AppToolNames.Publish);
            v0Writer.Tools.ShouldContain(AppToolNames.List);
            v0Writer.Tools.ShouldContain(AppToolNames.ReadState);
            v0Writer.Tools.ShouldContain(AppToolNames.WriteState);
            v0Writer.Tools.ShouldContain(AppToolNames.SqlQuery);
            v0Writer.Tools.ShouldContain(AppToolNames.SqlExec);
            v0Writer.Tools.ShouldContain(AppToolNames.GetBundle);

            var v0Plain = (await q.LoadAsync<AgentDefinition>("v0-plain"))!;
            v0Plain.Tools.ShouldNotContain(AppToolNames.SqlQuery);
            v0Plain.Tools.ShouldNotContain(AppToolNames.GetBundle);

            var v1HasApps = (await q.LoadAsync<AgentDefinition>("v1-has-apps"))!;
            v1HasApps.Tools.ShouldContain(AppToolNames.SqlQuery);
            v1HasApps.Tools.ShouldContain(AppToolNames.SqlExec);
            v1HasApps.Tools.ShouldContain(AppToolNames.GetBundle);
            v1HasApps.Tools.ShouldNotContain(AppToolNames.ReadState);
            v1HasApps.Tools.ShouldNotContain(AppToolNames.WriteState);

            var v1RemovedApps = (await q.LoadAsync<AgentDefinition>("v1-removed-apps"))!;
            v1RemovedApps.Tools.ShouldNotContain(AppToolNames.Publish);
            v1RemovedApps.Tools.ShouldNotContain(AppToolNames.SqlQuery);
            v1RemovedApps.Tools.ShouldNotContain(AppToolNames.SqlExec);
            v1RemovedApps.Tools.ShouldNotContain(AppToolNames.GetBundle);
        }

        // Idempotent second run.
        (await AppsToolsUpgrade.RunAsync(store, CancellationToken.None)).ShouldBe(0);
    }

    [Fact]
    public async Task app_get_bundle_allows_second_agent_in_new_room_to_inspect_and_republish_v2()
    {
        var w = await SeedAsync();
        var publish = new AppPublishTool(w.Clock);
        var getBundle = new AppGetBundleTool();
        var v1Html = "<!doctype html><html><body><h1>Original v1</h1></body></html>";

        // Original agent publishes personal app in room 1.
        (await publish.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "Handoff App", scope = "personal", html = v1Html }),
            Ctx(w, w.Owner, room: w.PrivateRoom),
            w.Services,
            CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Succeeded);

        // Outsider cannot read personal app bundle.
        (await getBundle.InvokeAsync(
            Call(AppGetBundleTool.Name, new { app = "handoff-app" }),
            Ctx(w, w.Outsider, room: new RoomId(Guid.NewGuid())),
            w.Services,
            CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);

        // Second agent in a new room reads paged slice then full v1 HTML.
        var newRoomCtx = new TurnContext(
            w.OrgId,
            new RoomId(Guid.NewGuid()),
            new ThreadId(Guid.NewGuid()),
            w.Owner,
            new HashSet<PersonId> { w.Owner },
            new AgentId("successor"),
            null,
            [new Initiator(InitiatorKind.Person, w.Owner.ToString())],
            new TurnId(Guid.NewGuid()));

        var sliceRes = await getBundle.InvokeAsync(
            Call(AppGetBundleTool.Name, new { app = "handoff-app", offset = 0, maxChars = 15 }),
            newRoomCtx,
            w.Services,
            CancellationToken.None);
        sliceRes.Outcome.ShouldBe(ToolOutcome.Succeeded, sliceRes.Content);
        using (var doc = JsonDocument.Parse(sliceRes.Content))
        {
            doc.RootElement.GetProperty("version").GetInt32().ShouldBe(1);
            doc.RootElement.GetProperty("total_chars").GetInt32().ShouldBe(v1Html.Length);
            doc.RootElement.GetProperty("offset").GetInt32().ShouldBe(0);
            doc.RootElement.GetProperty("truncated").GetBoolean().ShouldBeTrue();
            doc.RootElement.GetProperty("html").GetString().ShouldBe(v1Html[..15]);
        }

        var fullRes = await getBundle.InvokeAsync(
            Call(AppGetBundleTool.Name, new { app = "handoff-app" }),
            newRoomCtx,
            w.Services,
            CancellationToken.None);
        fullRes.Outcome.ShouldBe(ToolOutcome.Succeeded, fullRes.Content);
        string fetchedHtml;
        using (var doc = JsonDocument.Parse(fullRes.Content))
        {
            doc.RootElement.GetProperty("truncated").GetBoolean().ShouldBeFalse();
            fetchedHtml = doc.RootElement.GetProperty("html").GetString()!;
            fetchedHtml.ShouldBe(v1Html);
        }

        // Second agent edits and republishes v2.
        var v2Html = fetchedHtml.Replace("Original v1", "Updated v2", StringComparison.Ordinal);
        var v2Res = await publish.InvokeAsync(
            Call(AppPublishTool.Name, new
            {
                name = "Handoff App",
                slug = "handoff-app",
                scope = "personal",
                summary = "Picked up by successor agent",
                html = v2Html,
            }),
            newRoomCtx,
            w.Services,
            CancellationToken.None);
        v2Res.Outcome.ShouldBe(ToolOutcome.Succeeded, v2Res.Content);
        v2Res.Content.ShouldContain("v2");

        // Explicit version=1 still returns original HTML while default returns v2.
        var oldRes = await getBundle.InvokeAsync(
            Call(AppGetBundleTool.Name, new { app = "handoff-app", version = 1 }),
            newRoomCtx,
            w.Services,
            CancellationToken.None);
        oldRes.Outcome.ShouldBe(ToolOutcome.Succeeded, oldRes.Content);
        using (var doc = JsonDocument.Parse(oldRes.Content))
        {
            doc.RootElement.GetProperty("version").GetInt32().ShouldBe(1);
            doc.RootElement.GetProperty("html").GetString().ShouldBe(v1Html);
        }

        var latestRes = await getBundle.InvokeAsync(
            Call(AppGetBundleTool.Name, new { app = "handoff-app" }),
            newRoomCtx,
            w.Services,
            CancellationToken.None);
        latestRes.Outcome.ShouldBe(ToolOutcome.Succeeded, latestRes.Content);
        using (var doc = JsonDocument.Parse(latestRes.Content))
        {
            doc.RootElement.GetProperty("version").GetInt32().ShouldBe(2);
            doc.RootElement.GetProperty("html").GetString().ShouldBe(v2Html);
        }
    }

    [Fact]
    public async Task app_tools_enforce_viewers_can_edit_data_and_manager_only_ddl()
    {
        var w = await SeedAsync();
        var publish = new AppPublishTool(w.Clock);
        var writeState = new AppWriteStateTool(w.Clock);
        var sqlExec = new AppSqlExecTool();
        var html = "<!doctype html><html><body>shared app</body></html>";

        // Default shared app: viewersCanEditData = false
        (await publish.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "Shared Tracker", scope = "everyone", html }),
            Ctx(w, w.Owner), w.Services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Succeeded);

        // Non-manager viewer cannot write state or exec SQL
        var deniedState = await writeState.InvokeAsync(
            Call(AppWriteStateTool.Name, new { app = "shared-tracker", key = "k", value = 1 }),
            Ctx(w, w.Outsider), w.Services, CancellationToken.None);
        deniedState.Outcome.ShouldBe(ToolOutcome.Failed);
        deniedState.Content.ShouldContain("not authorized to edit data");

        var deniedSql = await sqlExec.InvokeAsync(
            Call(AppSqlExecTool.Name, new { app = "shared-tracker", sql = "CREATE TABLE x (id INTEGER PRIMARY KEY)" }),
            Ctx(w, w.Outsider), w.Services, CancellationToken.None);
        deniedSql.Outcome.ShouldBe(ToolOutcome.Failed);
        deniedSql.Content.ShouldContain("not authorized to edit data");

        // Manager initializes DB and republishes with viewersCanEditData = true
        (await sqlExec.InvokeAsync(
            Call(AppSqlExecTool.Name, new { app = "shared-tracker", sql = "CREATE TABLE notes (id INTEGER PRIMARY KEY AUTOINCREMENT, body TEXT)" }),
            Ctx(w, w.Owner), w.Services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Succeeded);

        (await publish.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "Shared Tracker", slug = "shared-tracker", scope = "everyone", viewersCanEditData = true, html }),
            Ctx(w, w.Owner), w.Services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Succeeded);

        // Omitting viewersCanEditData on a subsequent update preserves true
        (await publish.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "Shared Tracker", slug = "shared-tracker", scope = "everyone", html }),
            Ctx(w, w.Owner), w.Services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Succeeded);

        await using (var q = f.Query())
        {
            var app = await q.Query<MeshsteadApp>().Where(a => a.OrgId == w.OrgId.Value && a.Slug == "shared-tracker").SingleAsync();
            app.ViewersCanEditData.ShouldBeTrue();
        }

        // Viewer can now write state and run DML, but DDL is still refused
        (await writeState.InvokeAsync(
            Call(AppWriteStateTool.Name, new { app = "shared-tracker", key = "k", value = 2 }),
            Ctx(w, w.Outsider), w.Services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Succeeded);

        (await sqlExec.InvokeAsync(
            Call(AppSqlExecTool.Name, new { app = "shared-tracker", sql = "INSERT INTO notes (body) VALUES (?)", @params = new[] { "hi" } }),
            Ctx(w, w.Outsider), w.Services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Succeeded);

        var viewerDdl = await sqlExec.InvokeAsync(
            Call(AppSqlExecTool.Name, new { app = "shared-tracker", sql = "DROP TABLE notes" }),
            Ctx(w, w.Outsider), w.Services, CancellationToken.None);
        viewerDdl.Outcome.ShouldBe(ToolOutcome.Failed);
        viewerDdl.Content.ShouldContain("manager permission");

        // Switching scope to personal clears viewersCanEditData even if passed true
        (await publish.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "Shared Tracker", slug = "shared-tracker", scope = "personal", viewersCanEditData = true, html }),
            Ctx(w, w.Owner), w.Services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Succeeded);

        await using (var q = f.Query())
        {
            var app = await q.Query<MeshsteadApp>().Where(a => a.OrgId == w.OrgId.Value && a.Slug == "shared-tracker").SingleAsync();
            app.ScopeKind.ShouldBe(AppScopeKind.Personal);
            app.ViewersCanEditData.ShouldBeFalse();
        }
    }
}
