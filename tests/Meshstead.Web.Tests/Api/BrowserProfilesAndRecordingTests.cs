using System.Text.Json;
using Alba;
using Marten;
using Meshstead.BrowserProfiles;
using Meshstead.Connections;
using Meshstead.Jobs;
using Meshstead.Mcp;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.BrowserProfiles;
using Meshstead.Tools.Mcp;
using Meshstead.Web.BrowserProfiles;
using Meshstead.Web.Skills;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class BrowserProfilesAndRecordingTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string CanaryCookie = "canary_session_cookie_value_7f9a";
    private const string CanaryLocalStorage = "canary_local_storage_token_8e4b";
    private const string CanaryHeldSecret = "canary-held-secret-999-xyz";

    private sealed class FakeBrowserMcpClient : IMcpStdioClient
    {
        public List<(string Slug, string RemoteTool, string ArgsJson, string? WorkspaceKey)> Calls { get; } = [];
        public Func<string, string, McpCallResult>? Handler { get; set; }

        public Task<McpSyncResult> DiscoverToolsAsync(
            OrgId org,
            string slug,
            string command,
            IReadOnlyList<string> args,
            IReadOnlyDictionary<string, string> env,
            CancellationToken ct,
            IReadOnlyDictionary<string, string>? plainEnv = null) =>
            Task.FromResult(new McpSyncResult([]));

        public Task<McpCallResult> CallToolAsync(
            OrgId org,
            RoomId? room,
            McpServer server,
            IReadOnlyDictionary<string, string> env,
            string remoteToolName,
            string argumentsJson,
            CancellationToken ct,
            IReadOnlyDictionary<string, string>? plainEnv = null,
            string? workspaceKeyOverride = null,
            IMcpElicitationHandler? elicitationHandler = null)
        {
            Calls.Add((server.Slug, remoteToolName, argumentsJson, workspaceKeyOverride));
            if (Handler is not null)
                return Task.FromResult(Handler(remoteToolName, argumentsJson));
            return Task.FromResult(new McpCallResult(false, """### Result\n{"ok":true}\n### Ran Playwright code\n```js\n```"""));
        }
    }

    private async Task<IAlbaHost> CreateHostWithMcpAsync(FakeBrowserMcpClient mcp, string? keyDirOverride = null)
    {
        var keyDir = keyDirOverride ?? f.KeyDir;
        var connStr = new Npgsql.NpgsqlConnectionStringBuilder(f.ConnectionString) { MaxPoolSize = 15 }.ConnectionString;
        var host = await AlbaHost.For<Program>(x =>
        {
            x.UseSetting("ConnectionStrings:Meshstead", connStr);
            x.UseSetting("Meshstead:SetupToken", MeshsteadFixture.SetupToken);
            x.UseSetting("Meshstead:Providers:echo:Kind", "echo");
            x.UseSetting("Meshstead:DataDir", f.DataDir);
            x.UseSetting("Meshstead:Secrets:KeyDir", keyDir);
            x.UseSetting("Meshstead:Artifacts:Root", f.ArtifactsRoot);
            x.UseSetting("Meshstead:PublicUrl", "https://meshstead.test");
            x.UseSetting("Meshstead:Channels:Telegram:PollingEnabled", "false");
            x.UseSetting("Meshstead:Channels:Discord:GatewayEnabled", "false");
            x.UseSetting("Meshstead:Channels:Slack:SocketEnabled", "false");
            x.ConfigureTestServices(services =>
            {
                services.DisableAllExternalWolverineTransports();
                services.RunWolverineInSoloMode();
                services.AddSingleton<ISandboxClient>(f.Sandbox);
                services.AddSingleton<IKnownSecrets>(f.Secrets);
                services.AddSingleton<IMcpStdioClient>(mcp);
                services.AddAuthentication(o =>
                {
                    o.DefaultScheme = TestAuthHandler.SchemeName;
                    o.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                    o.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
            });
        });
        return host;
    }

    [Fact]
    public async Task unauthenticated_requests_return_401_and_wall_1_refuses_outsiders_and_shared_rooms()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var owner = (await f.AddPersonAsync(admin, "Owner")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;
        await f.CreateAgentAsync(admin);

        var sharedRoom = await f.CreateSharedRoomAsync(owner, "Shared Team", [admin], ["jules"]);
        var sharedThread = await f.StartThreadAsync(owner, sharedRoom);
        var privateRoom = await f.PrivateRoomAsync(owner);
        var privateThread = await f.StartThreadAsync(owner, privateRoom);

        var randomProfile = Guid.NewGuid();
        // 1. All 6 routes reject unauthenticated callers with 401.
        await f.Host.Scenario(s => { s.Get.Url("/api/me/browser-profiles"); s.StatusCodeShouldBe(401); });
        await f.Host.Scenario(s => { s.Delete.Url($"/api/me/browser-profiles/{randomProfile}"); s.StatusCodeShouldBe(401); });
        await f.Host.Scenario(s => { s.Get.Url($"/api/threads/{privateThread}/browser-session?agent=jules"); s.StatusCodeShouldBe(401); });
        await f.Host.Scenario(s => { s.Post.Json(new { agent = "jules" }).ToUrl($"/api/threads/{privateThread}/browser-session/save"); s.StatusCodeShouldBe(401); });
        await f.Host.Scenario(s => { s.Post.Json(new { agent = "jules" }).ToUrl($"/api/threads/{privateThread}/screen/recording/start"); s.StatusCodeShouldBe(401); });
        await f.Host.Scenario(s => { s.Post.Json(new { agent = "jules" }).ToUrl($"/api/threads/{privateThread}/screen/recording/stop"); s.StatusCodeShouldBe(401); });

        // 2. Outsider gets 404 BEFORE body/room validation on every thread route.
        await f.Host.Scenario(s => { s.AsPerson(outsider); s.Get.Url($"/api/threads/{privateThread}/browser-session?agent=jules"); s.StatusCodeShouldBe(404); });
        await f.Host.Scenario(s => { s.AsPerson(outsider); s.Post.Json(new { agent = "" }).ToUrl($"/api/threads/{privateThread}/browser-session/save"); s.StatusCodeShouldBe(404); });
        await f.Host.Scenario(s => { s.AsPerson(outsider); s.Post.Json(new { agent = "" }).ToUrl($"/api/threads/{privateThread}/screen/recording/start"); s.StatusCodeShouldBe(404); });
        await f.Host.Scenario(s => { s.AsPerson(outsider); s.Post.Json(new { agent = "" }).ToUrl($"/api/threads/{privateThread}/screen/recording/stop"); s.StatusCodeShouldBe(404); });

        // 3. Shared room: GET reports PrivateEligible == false; POST save/start/stop return 400.
        var statusRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(owner);
            s.Get.Url($"/api/threads/{sharedThread}/browser-session?agent=jules");
            s.StatusCodeShouldBe(200);
        });
        var status = (await statusRes.ReadAsJsonAsync<ThreadBrowserSessionStatusView>()).ShouldNotBeNull();
        status.PrivateEligible.ShouldBeFalse();
        status.Profile.ShouldBeNull();
        status.RecordingActive.ShouldBeFalse();

        await f.Host.Scenario(s => { s.AsPerson(owner); s.Post.Json(new { agent = "jules" }).ToUrl($"/api/threads/{sharedThread}/browser-session/save"); s.StatusCodeShouldBe(400); });
        await f.Host.Scenario(s => { s.AsPerson(owner); s.Post.Json(new { agent = "jules" }).ToUrl($"/api/threads/{sharedThread}/screen/recording/start"); s.StatusCodeShouldBe(400); });
        await f.Host.Scenario(s => { s.AsPerson(owner); s.Post.Json(new { agent = "jules" }).ToUrl($"/api/threads/{sharedThread}/screen/recording/stop"); s.StatusCodeShouldBe(400); });
    }

    [Fact]
    public async Task save_list_cross_user_delete_and_owner_delete_round_trip_without_leaking_cookies()
    {
        var mcp = new FakeBrowserMcpClient
        {
            Handler = (_, args) =>
            {
                if (args.Contains("storageState", StringComparison.Ordinal))
                {
                    var state = new
                    {
                        ok = true,
                        state = new
                        {
                            cookies = new[]
                            {
                                new { name = "sid", value = CanaryCookie, domain = ".portal.example.test", path = "/" },
                            },
                            origins = new[]
                            {
                                new
                                {
                                    origin = "https://portal.example.test",
                                    localStorage = new[] { new { name = "auth", value = CanaryLocalStorage } },
                                },
                            },
                        },
                    };
                    var json = JsonSerializer.Serialize(state);
                    return new McpCallResult(false, $"### Result\n{json}\n### Ran Playwright code\n```js\n```");
                }

                if (args.Contains("__meshsteadRecording", StringComparison.Ordinal))
                {
                    return new McpCallResult(false, "### Result\n{\"ok\":true,\"active\":false,\"stepCount\":0,\"maskedFields\":0,\"startedAt\":null}\n### Ran Playwright code\n```js\n```");
                }

                return new McpCallResult(false, "### Result\n{\"ok\":true}\n### Ran Playwright code\n```js\n```");
            },
        };

        await using var host = await CreateHostWithMcpAsync(mcp);
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var owner = (await f.AddPersonAsync(admin, "Owner")).PersonId;
        var other = (await f.AddPersonAsync(admin, "Other")).PersonId;
        await f.CreateAgentAsync(admin);
        var privateRoom = await f.PrivateRoomAsync(owner);
        var privateThread = await f.StartThreadAsync(owner, privateRoom);

        // Save profile from live browser session.
        var saveRes = await host.Scenario(s =>
        {
            s.AsPerson(owner);
            s.Post.Json(new SaveThreadBrowserProfileRequest("jules")).ToUrl($"/api/threads/{privateThread}/browser-session/save");
            s.StatusCodeShouldBe(200);
        });
        var saveRaw = await saveRes.ReadAsTextAsync();
        saveRaw.ShouldNotContain(CanaryCookie);
        saveRaw.ShouldNotContain(CanaryLocalStorage);

        var saved = (await saveRes.ReadAsJsonAsync<BrowserProfileView>()).ShouldNotBeNull();
        saved.ScopeKind.ShouldBe(BrowserProfileScopeKind.Personal);
        saved.AgentId.ShouldBe("jules");
        saved.Domains.ShouldBe(["portal.example.test"]);
        saved.CookieCount.ShouldBe(1);
        saved.OriginCount.ShouldBe(1);

        // Scoped daemon slug was used for snapshot (never shared builtin_browser).
        mcp.Calls.ShouldContain(c => c.Slug == $"builtin_browser_p_{owner:N}_jules");

        // SecretBlob exists encrypted in DB; neither profile nor blob contains plaintext cookies.
        Guid firstBlobId;
        await using (var q = f.Query())
        {
            var profileDoc = (await q.LoadAsync<BrowserProfile>(saved.Id)).ShouldNotBeNull();
            firstBlobId = profileDoc.SecretBlobId;
            var blobDoc = (await q.LoadAsync<SecretBlob>(profileDoc.SecretBlobId)).ShouldNotBeNull();
            JsonSerializer.Serialize(profileDoc).ShouldNotContain(CanaryCookie);
            JsonSerializer.Serialize(blobDoc).ShouldNotContain(CanaryCookie);
            JsonSerializer.Serialize(blobDoc).ShouldNotContain(CanaryLocalStorage);
        }

        // Second save overwrites the existing BrowserProfile in-place (optimistic concurrency) and deletes the old SecretBlob.
        var saveAgainRes = await host.Scenario(s =>
        {
            s.AsPerson(owner);
            s.Post.Json(new SaveThreadBrowserProfileRequest("jules")).ToUrl($"/api/threads/{privateThread}/browser-session/save");
            s.StatusCodeShouldBe(200);
        });
        var savedAgain = (await saveAgainRes.ReadAsJsonAsync<BrowserProfileView>()).ShouldNotBeNull();
        savedAgain.Id.ShouldBe(saved.Id);
        await using (var q = f.Query())
        {
            (await q.Query<BrowserProfile>().CountAsync()).ShouldBe(1);
            (await q.Query<SecretBlob>().CountAsync()).ShouldBe(1);
            var updatedDoc = (await q.LoadAsync<BrowserProfile>(saved.Id)).ShouldNotBeNull();
            updatedDoc.SecretBlobId.ShouldNotBe(firstBlobId);
            (await q.LoadAsync<SecretBlob>(firstBlobId)).ShouldBeNull();
        }

        // GET /api/me/browser-profiles returns metadata only.
        var listRes = await host.Scenario(s =>
        {
            s.AsPerson(owner);
            s.Get.Url("/api/me/browser-profiles");
            s.StatusCodeShouldBe(200);
        });
        var listRaw = await listRes.ReadAsTextAsync();
        listRaw.ShouldNotContain(CanaryCookie);
        listRaw.ShouldNotContain(CanaryLocalStorage);
        var list = (await listRes.ReadAsJsonAsync<List<BrowserProfileView>>()).ShouldNotBeNull();
        list.Count.ShouldBe(1);
        list[0].Id.ShouldBe(saved.Id);
        list[0].AgentName.ShouldNotBeNullOrWhiteSpace();

        // GET /api/threads/{threadId}/browser-session reports PrivateEligible + saved Profile.
        var statusRes = await host.Scenario(s =>
        {
            s.AsPerson(owner);
            s.Get.Url($"/api/threads/{privateThread}/browser-session?agent=jules");
            s.StatusCodeShouldBe(200);
        });
        var status = (await statusRes.ReadAsJsonAsync<ThreadBrowserSessionStatusView>()).ShouldNotBeNull();
        status.PrivateEligible.ShouldBeTrue();
        status.SecretKeyConfigured.ShouldBeTrue();
        status.Profile.ShouldNotBeNull();
        status.Profile.Id.ShouldBe(saved.Id);

        // Cross-user DELETE returns 404 and leaves both BrowserProfile and SecretBlob intact.
        await host.Scenario(s =>
        {
            s.AsPerson(other);
            s.Delete.Url($"/api/me/browser-profiles/{saved.Id}");
            s.StatusCodeShouldBe(404);
        });
        await using (var q = f.Query())
        {
            (await q.Query<BrowserProfile>().CountAsync()).ShouldBe(1);
            (await q.Query<SecretBlob>().CountAsync()).ShouldBe(1);
        }

        // Owner DELETE returns 204, clears live browser context, and deletes BOTH profile + blob.
        await host.Scenario(s =>
        {
            s.AsPerson(owner);
            s.Delete.Url($"/api/me/browser-profiles/{saved.Id}");
            s.StatusCodeShouldBe(204);
        });
        mcp.Calls.ShouldContain(c => c.ArgsJson.Contains("clearCookies", StringComparison.Ordinal));
        await using (var q = f.Query())
        {
            (await q.Query<BrowserProfile>().CountAsync()).ShouldBe(0);
            (await q.Query<SecretBlob>().CountAsync()).ShouldBe(0);
        }
    }

    [Fact]
    public async Task record_to_skill_masks_secrets_fails_closed_on_secret_list_error_and_saves_as_skill()
    {
        var recordingActive = false;
        var nextSteps = new List<object>();

        var mcp = new FakeBrowserMcpClient
        {
            Handler = (_, args) =>
            {
                if (args.Contains("exposeBinding", StringComparison.Ordinal))
                {
                    recordingActive = true;
                    return new McpCallResult(false, "### Result\n{\"ok\":true,\"active\":true,\"stepCount\":1,\"maskedFields\":0,\"startedAt\":1734567890000}\n### Ran Playwright code\n```js\n```");
                }

                if (args.Contains("rec.active = false", StringComparison.Ordinal))
                {
                    recordingActive = false;
                    var payload = JsonSerializer.Serialize(new
                    {
                        ok = true,
                        active = false,
                        steps = nextSteps,
                        maskedFields = nextSteps.Count > 0 ? 1 : 0,
                        startedAt = 1734567890000,
                    });
                    return new McpCallResult(false, $"### Result\n{payload}\n### Ran Playwright code\n```js\n```");
                }

                if (args.Contains("__meshsteadRecording", StringComparison.Ordinal))
                {
                    var state = JsonSerializer.Serialize(new
                    {
                        ok = true,
                        active = recordingActive,
                        stepCount = recordingActive ? 4 : 0,
                        maskedFields = recordingActive ? 1 : 0,
                        startedAt = recordingActive ? 1734567890000 : (long?)null,
                    });
                    return new McpCallResult(false, $"### Result\n{state}\n### Ran Playwright code\n```js\n```");
                }

                return new McpCallResult(false, "### Result\n{\"ok\":true}\n### Ran Playwright code\n```js\n```");
            },
        };

        await using var host = await CreateHostWithMcpAsync(mcp);
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var owner = (await f.AddPersonAsync(admin, "Owner")).PersonId;
        await f.CreateAgentAsync(admin);
        var privateRoom = await f.PrivateRoomAsync(owner);
        var privateThread = await f.StartThreadAsync(owner, privateRoom);

        // Start recording.
        var startRes = await host.Scenario(s =>
        {
            s.AsPerson(owner);
            s.Post.Json(new StartBrowserRecordingRequest("jules")).ToUrl($"/api/threads/{privateThread}/screen/recording/start");
            s.StatusCodeShouldBe(200);
        });
        var started = (await startRes.ReadAsJsonAsync<BrowserRecordingStateView>()).ShouldNotBeNull();
        started.Active.ShouldBeTrue();
        f.Sandbox.Runs.ShouldContain(r => r.Request.Command.Contains("meshstead-screen ensure", StringComparison.Ordinal));

        // Status reflects active recording.
        var statusRes = await host.Scenario(s =>
        {
            s.AsPerson(owner);
            s.Get.Url($"/api/threads/{privateThread}/browser-session?agent=jules");
            s.StatusCodeShouldBe(200);
        });
        var status = (await statusRes.ReadAsJsonAsync<ThreadBrowserSessionStatusView>()).ShouldNotBeNull();
        status.RecordingActive.ShouldBeTrue();
        status.RecordedStepCount.ShouldBe(4);
        status.MaskedFieldCount.ShouldBe(1);

        // Fail-closed: if IKnownSecrets throws, stop returns 503 and does not return an unscrubbed draft.
        nextSteps.AddRange([
            new { kind = "navigate", url = "https://portal.example.test/login", selector = (string?)null, label = (string?)null, value = (string?)null, atMs = 1L },
            new { kind = "fill", url = "https://portal.example.test/login", selector = "input[name=\"note\"]", label = "Note", value = CanaryHeldSecret, atMs = 2L },
            new { kind = "fill_secret", url = "https://portal.example.test/login", selector = "input[type=\"password\"]", label = "Password", value = (string?)null, atMs = 3L },
            new { kind = "click", url = "https://portal.example.test/login", selector = "button[type=\"submit\"]", label = "Sign in", value = (string?)null, atMs = 4L },
        ]);
        f.Secrets.Held = [CanaryHeldSecret];
        f.Secrets.Fails = true;
        await host.Scenario(s =>
        {
            s.AsPerson(owner);
            s.Post.Json(new StopBrowserRecordingRequest("jules", "portal-login")).ToUrl($"/api/threads/{privateThread}/screen/recording/stop");
            s.StatusCodeShouldBe(503);
        });

        // Recover secrets listing -> stop compiles scrubbed draft with masked password + upgraded pasted held secret.
        f.Secrets.Fails = false;
        var stopRes = await host.Scenario(s =>
        {
            s.AsPerson(owner);
            s.Post.Json(new StopBrowserRecordingRequest("jules", "portal-login")).ToUrl($"/api/threads/{privateThread}/screen/recording/stop");
            s.StatusCodeShouldBe(200);
        });
        var draftRaw = await stopRes.ReadAsTextAsync();
        draftRaw.ShouldNotContain(CanaryHeldSecret);
        var draft = (await stopRes.ReadAsJsonAsync<CompiledBrowserSkillDraft>()).ShouldNotBeNull();
        draft.Name.ShouldBe("portal-login");
        draft.Hosts.ShouldContain("portal.example.test");
        draft.MaskedFieldCount.ShouldBeGreaterThanOrEqualTo(2);
        draft.Body.ShouldContain("vault_fill");

        // Save compiled draft directly via POST /api/agents/{agentId}/skills.
        var saveSkillRes = await host.Scenario(s =>
        {
            s.AsPerson(owner);
            s.Post.Json(new CreateSkillRequest(draft.Name, draft.Description, draft.Body, Scope: "room", RoomId: privateRoom))
                .ToUrl("/api/agents/jules/skills");
            s.StatusCodeShouldBe(200);
        });
        var createdSkill = (await saveSkillRes.ReadAsJsonAsync<SkillCreated>()).ShouldNotBeNull();
        createdSkill.Name.ShouldBe(draft.Name);

        // Stop with 0 steps returns 400.
        nextSteps.Clear();
        await host.Scenario(s =>
        {
            s.AsPerson(owner);
            s.Post.Json(new StopBrowserRecordingRequest("jules")).ToUrl($"/api/threads/{privateThread}/screen/recording/stop");
            s.StatusCodeShouldBe(400);
        });
    }

    [Fact]
    public async Task missing_secrets_key_reports_unconfigured_and_refuses_save_with_503()
    {
        var emptyKeyDir = Path.Combine(Path.GetTempPath(), "meshstead-nokey-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(emptyKeyDir);
        try
        {
            var mcp = new FakeBrowserMcpClient();
            await using var host = await CreateHostWithMcpAsync(mcp, keyDirOverride: emptyKeyDir);
            var admin = (await f.SetupOrgAsync("Admin")).PersonId;
            var owner = (await f.AddPersonAsync(admin, "Owner")).PersonId;
            await f.CreateAgentAsync(admin);
            var privateRoom = await f.PrivateRoomAsync(owner);
            var privateThread = await f.StartThreadAsync(owner, privateRoom);

            var statusRes = await host.Scenario(s =>
            {
                s.AsPerson(owner);
                s.Get.Url($"/api/threads/{privateThread}/browser-session?agent=jules");
                s.StatusCodeShouldBe(200);
            });
            var status = (await statusRes.ReadAsJsonAsync<ThreadBrowserSessionStatusView>()).ShouldNotBeNull();
            status.SecretKeyConfigured.ShouldBeFalse();

            await host.Scenario(s =>
            {
                s.AsPerson(owner);
                s.Post.Json(new SaveThreadBrowserProfileRequest("jules")).ToUrl($"/api/threads/{privateThread}/browser-session/save");
                s.StatusCodeShouldBe(503);
            });
        }
        finally
        {
            Directory.Delete(emptyKeyDir, recursive: true);
        }
    }

    [Fact]
    public async Task lifecycle_cascades_delete_browser_profiles_and_secret_blobs()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var orgId = await f.OrgOfAsync(admin);
        await f.CreateAgentAsync(admin);
        await f.PrivateRoomAsync(member);

        var jobId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new Job
            {
                Id = jobId,
                OrgId = orgId,
                Owner = member,
                Agent = "jules",
                Name = "Portal nightly",
                Schedule = new JobSchedule("0 3 * * *", null),
                TimeZone = "UTC",
                State = JobState.On,
            });
            await s.SaveChangesAsync();
        }

        using (var scope = f.Host.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<BrowserProfileStore>();
            var jobPrep = store.PrepareUpsert(
                BrowserProfileScope.Job(orgId, member, "jules", jobId),
                null,
                "{\"cookies\":[],\"origins\":[]}",
                ["job.example.test"],
                0,
                0,
                now);
            await store.SavePreparedAsync(jobPrep, CancellationToken.None);

            var personalPrep = store.PrepareUpsert(
                BrowserProfileScope.Personal(orgId, member, "jules"),
                null,
                "{\"cookies\":[],\"origins\":[]}",
                ["personal.example.test"],
                0,
                0,
                now);
            await store.SavePreparedAsync(personalPrep, CancellationToken.None);
        }

        await using (var q = f.Query())
        {
            (await q.Query<BrowserProfile>().CountAsync()).ShouldBe(2);
            (await q.Query<SecretBlob>().CountAsync()).ShouldBe(2);
        }

        // Deleting the job removes its job-scoped BrowserProfile + SecretBlob (leaves personal profile intact).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Delete.Url($"/api/jobs/{jobId}");
            s.StatusCodeShouldBe(204);
        });
        await using (var q = f.Query())
        {
            var remaining = await q.Query<BrowserProfile>().ToListAsync();
            remaining.Count.ShouldBe(1);
            remaining[0].ScopeKind.ShouldBe(BrowserProfileScopeKind.Personal);
            (await q.Query<SecretBlob>().CountAsync()).ShouldBe(1);
        }

        // Deactivating the person removes their remaining personal BrowserProfile + SecretBlob.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Url($"/api/admin/people/{member}/deactivate");
            s.StatusCodeShouldBe(204);
        });
        await using (var q = f.Query())
        {
            (await q.Query<BrowserProfile>().CountAsync()).ShouldBe(0);
            (await q.Query<SecretBlob>().CountAsync()).ShouldBe(0);
        }

        // Archiving/deleting an agent removes any browser profiles scoped to that agent.
        using (var scope = f.Host.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<BrowserProfileStore>();
            var adminPrep = store.PrepareUpsert(
                BrowserProfileScope.Personal(orgId, admin, "jules"),
                null,
                "{\"cookies\":[],\"origins\":[]}",
                ["admin.example.test"],
                0,
                0,
                now);
            await store.SavePreparedAsync(adminPrep, CancellationToken.None);
        }
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Delete.Url("/api/agents/jules");
            s.StatusCodeShouldBe(204);
        });
        await using (var q = f.Query())
        {
            (await q.Query<BrowserProfile>().CountAsync()).ShouldBe(0);
            (await q.Query<SecretBlob>().CountAsync()).ShouldBe(0);
        }
    }
}
