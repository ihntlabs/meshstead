using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Connections;
using Meshstead.Knowledge;
using Meshstead.Mcp;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Search;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.Admin;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class AdminHarnessToolsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static TurnContext TurnFor(
        Guid orgId, Guid roomId, Guid threadId, Guid speakerId, string agentId,
        IReadOnlyList<Initiator>? initiators = null) =>
        new(new OrgId(orgId), new RoomId(roomId), new ThreadId(threadId), new PersonId(speakerId),
            new HashSet<PersonId> { new(speakerId) }, new AgentId(agentId), null, initiators ?? [], new TurnId(Guid.NewGuid()));

    [Fact]
    public async Task admin_inspect_harness_returns_secret_free_state_for_admin_and_refuses_non_admin()
    {
        var fam = await f.FamilyAsync();
        await f.EnablePluginsAsync(fam.Jeff, "github");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var registry = f.Host.Services.GetRequiredService<ToolRegistry>();
        registry.TryGet(AdminInspectHarnessTool.Name, out var inspectTool).ShouldBeTrue();
        inspectTool.Definition.Effect.ShouldBe(ToolEffect.Read);

        const string secretSearchKey = "bsa-secret-key-should-never-leak-12345";
        const string secretProviderKey = "sk-provider-secret-should-never-leak-67890";
        const string secretExtMemKey = "ext-mem-secret-should-never-leak-abcde";
        const string secretOAuthClientSecret = "gho-oauth-secret-should-never-leak-99999";

        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var protector = f.Host.Services.GetRequiredService<ISecretProtector>();
            session.Store(new OrgGroup
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                Name = "Parents",
                Slug = "parents",
                Description = "Parents group",
                Members = [fam.Jeff, fam.Amanda],
                Managers = [fam.Jeff],
            });
            session.Store(new SearchSetting
            {
                Id = orgId,
                Kind = SearchSetting.Brave,
                ProtectedKey = protector.Protect(secretSearchKey),
                KeyLast4 = "2345",
            });
            session.Store(new StoredProvider
            {
                Id = "custom-openai",
                OrgId = orgId,
                Kind = ProviderKinds.OpenAiCompatible,
                BaseUrl = "https://api.example.com/v1",
                ProtectedKey = protector.Protect(secretProviderKey),
                KeyLast4 = "7890",
            });
            session.Store(new ExternalMemoryConfig
            {
                OrgId = orgId,
                ProviderKind = ExternalMemoryProviderKind.Hindsight,
                BaseUrl = "https://memory.example.com",
                EncryptedApiKey = protector.Protect(secretExtMemKey),
                ApiKeyLast4 = "bcde",
                Mode = ExternalMemoryMode.Augment,
                IsolatePrivateByAgent = true,
            });
            session.Store(new McpServer
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                Slug = "demo",
                Name = "Demo MCP",
                Transport = McpTransportKind.Http,
                Url = "https://mcp.example.com",
                Enabled = true,
                Tools = [new McpToolSpec("ping", "mcp_demo_ping", "Ping", "{}", ToolEffect.Read, true, false)],
            });
            session.Store(new OAuthClientsConfig
            {
                OrgId = orgId,
                Apps =
                {
                    ["github"] = new OAuthAppEntry
                    {
                        Enabled = true,
                        ClientId = "Iv1.testclientid",
                        EncryptedClientSecret = protector.Protect(secretOAuthClientSecret),
                        ClientSecretLast4 = "9999",
                    },
                },
            });
            await session.SaveChangesAsync();
        }

        await using var scope = f.Host.Services.CreateAsyncScope();

        // Read-only tool requires no approval card
        var adminTurn = TurnFor(orgId, fam.PJ, fam.PJThread, fam.Jeff, "jules");
        (await inspectTool.ApprovalNeededAsync(new ToolCall("i0", AdminInspectHarnessTool.Name, "{}"), adminTurn, scope.ServiceProvider, CancellationToken.None))
            .ShouldBeNull();

        // Non-admin Amanda is refused
        var amandaTurn = TurnFor(orgId, fam.G, fam.GThread, fam.Amanda, "jules");
        var nonAdminRes = await inspectTool.InvokeAsync(new ToolCall("i1", AdminInspectHarnessTool.Name, "{}"), amandaTurn, scope.ServiceProvider, CancellationToken.None);
        nonAdminRes.Outcome.ShouldBe(ToolOutcome.Failed);

        // Scheduled job is refused
        var jobTurn = TurnFor(orgId, fam.PJ, fam.PJThread, fam.Jeff, "jules", [new Initiator(InitiatorKind.Job, Guid.NewGuid().ToString())]);
        var jobRes = await inspectTool.InvokeAsync(new ToolCall("i2", AdminInspectHarnessTool.Name, "{}"), jobTurn, scope.ServiceProvider, CancellationToken.None);
        jobRes.Outcome.ShouldBe(ToolOutcome.Failed);

        // Admin Jeff gets full secret-free JSON
        var okRes = await inspectTool.InvokeAsync(new ToolCall("i3", AdminInspectHarnessTool.Name, "{}"), adminTurn, scope.ServiceProvider, CancellationToken.None);
        okRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
        okRes.Content.ShouldNotContain(secretSearchKey);
        okRes.Content.ShouldNotContain(secretProviderKey);
        okRes.Content.ShouldNotContain(secretExtMemKey);
        okRes.Content.ShouldNotContain(secretOAuthClientSecret);
        okRes.Content.ShouldNotContain("protectedKey", Case.Insensitive);
        okRes.Content.ShouldNotContain("encryptedApiKey", Case.Insensitive);
        okRes.Content.ShouldNotContain("encryptedClientSecret", Case.Insensitive);
        okRes.Content.ShouldNotContain("clientSecret", Case.Insensitive);

        using var doc = JsonDocument.Parse(okRes.Content);
        var root = doc.RootElement;
        root.GetProperty("people").GetArrayLength().ShouldBeGreaterThanOrEqualTo(2);
        root.GetProperty("groups").EnumerateArray().Any(g => g.GetProperty("name").GetString() == "Parents").ShouldBeTrue();
        root.GetProperty("rooms").GetArrayLength().ShouldBeGreaterThanOrEqualTo(1);
        root.GetProperty("agents").GetArrayLength().ShouldBeGreaterThanOrEqualTo(1);
        root.GetProperty("agents")[0].GetProperty("runtime").GetString().ShouldNotBeNullOrWhiteSpace();
        root.GetProperty("externalGovernance").GetProperty("allowWorkspaceHosts").GetBoolean().ShouldBeTrue();
        root.GetProperty("externalGovernance").GetProperty("allowSshWorkspaces").GetBoolean().ShouldBeTrue();
        root.GetProperty("workspaceHosts").ValueKind.ShouldBe(JsonValueKind.Array);
        root.GetProperty("lanBridges").ValueKind.ShouldBe(JsonValueKind.Array);
        root.GetProperty("sshTargets").ValueKind.ShouldBe(JsonValueKind.Array);
        okRes.Content.ShouldNotContain("secretBlobId", Case.Insensitive);
        root.GetProperty("providers").EnumerateArray().Any(p => p.GetProperty("id").GetString() == "custom-openai").ShouldBeTrue();
        root.GetProperty("capabilities").GetProperty("search").GetProperty("kind").GetString().ShouldBe(SearchSetting.Brave);
        root.GetProperty("externalMemory").GetProperty("isolatePrivateByAgent").GetBoolean().ShouldBeTrue();
        root.GetProperty("mcpServers").EnumerateArray().Any(m => m.GetProperty("slug").GetString() == "demo").ShouldBeTrue();
        var ghOAuth = root.GetProperty("oauthApps").EnumerateArray().Single(o => o.GetProperty("id").GetString() == "github");
        ghOAuth.GetProperty("configured").GetBoolean().ShouldBeTrue();
        ghOAuth.GetProperty("enabled").GetBoolean().ShouldBeTrue();
        ghOAuth.GetProperty("source").GetString().ShouldBe("org");
        ghOAuth.GetProperty("callbackPath").GetString().ShouldBe("/api/oauth/connections/github/callback");
    }

    [Fact]
    public async Task admin_manage_room_requires_single_call_approval_and_updates_room_and_audits()
    {
        var fam = await f.FamilyAsync();
        await f.EnablePluginsAsync(fam.Jeff, "github");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var registry = f.Host.Services.GetRequiredService<ToolRegistry>();
        registry.TryGet(AdminManageRoomTool.Name, out var roomTool).ShouldBeTrue();

        var groupId = Guid.NewGuid();
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(new OrgGroup
            {
                Id = groupId,
                OrgId = orgId,
                Name = "Robotics",
                Slug = "robotics",
                Members = [fam.Amanda],
            });
            await session.SaveChangesAsync();
        }

        await using var scope = f.Host.Services.CreateAsyncScope();
        var adminTurn = TurnFor(orgId, fam.PJ, fam.PJThread, fam.Jeff, "jules");
        var amandaTurn = TurnFor(orgId, fam.G, fam.GThread, fam.Amanda, "jules");

        var createArgs = JsonSerializer.Serialize(new
        {
            action = "create",
            name = "Lab Room",
            group_id = groupId.ToString(),
            open_to_group = true,
            agents = new[] { "jules" },
        });

        // Non-admin refused at approval check
        (await roomTool.ApprovalNeededAsync(new ToolCall("r0", AdminManageRoomTool.Name, createArgs), amandaTurn, scope.ServiceProvider, CancellationToken.None))!
            .Failure.ShouldNotBeNull();

        // Admin gets single-call approval need (TurnKey == null, StandingKey == null)
        var need = await roomTool.ApprovalNeededAsync(new ToolCall("r1", AdminManageRoomTool.Name, createArgs), adminTurn, scope.ServiceProvider, CancellationToken.None);
        need.ShouldNotBeNull().Failure.ShouldBeNull();
        need.Target.ShouldBe(Scope.Org(new OrgId(orgId)));
        need.TurnKey.ShouldBeNull();
        need.StandingKey.ShouldBeNull();

        var createRes = await roomTool.InvokeAsync(new ToolCall("r1", AdminManageRoomTool.Name, createArgs), adminTurn, scope.ServiceProvider, CancellationToken.None);
        createRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
        var createdRoomId = JsonDocument.Parse(createRes.Content).RootElement.GetProperty("room_id").GetGuid();

        // Rename, set_people, set_access, archive
        var renameArgs = JsonSerializer.Serialize(new { action = "rename", room_id = createdRoomId, name = "Robotics Lab" });
        (await roomTool.InvokeAsync(new ToolCall("r2", AdminManageRoomTool.Name, renameArgs), adminTurn, scope.ServiceProvider, CancellationToken.None))
            .Outcome.ShouldBe(ToolOutcome.Succeeded);

        var setPeopleArgs = JsonSerializer.Serialize(new { action = "set_people", room_id = createdRoomId, people = new[] { fam.Jeff, fam.Amanda } });
        (await roomTool.InvokeAsync(new ToolCall("r3", AdminManageRoomTool.Name, setPeopleArgs), adminTurn, scope.ServiceProvider, CancellationToken.None))
            .Outcome.ShouldBe(ToolOutcome.Succeeded);

        var setAccessArgs = JsonSerializer.Serialize(new { action = "set_access", room_id = createdRoomId, open_to_org = true, group_id = (string?)null, open_to_group = false });
        (await roomTool.InvokeAsync(new ToolCall("r4", AdminManageRoomTool.Name, setAccessArgs), adminTurn, scope.ServiceProvider, CancellationToken.None))
            .Outcome.ShouldBe(ToolOutcome.Succeeded);

        var archiveArgs = JsonSerializer.Serialize(new { action = "archive", room_id = createdRoomId, archived = true });
        (await roomTool.InvokeAsync(new ToolCall("r5", AdminManageRoomTool.Name, archiveArgs), adminTurn, scope.ServiceProvider, CancellationToken.None))
            .Outcome.ShouldBe(ToolOutcome.Succeeded);

        await using var q = f.Host.DocumentStore().QuerySession();
        var room = await q.LoadAsync<Room>(createdRoomId);
        room.ShouldNotBeNull();
        room.Name.ShouldBe("Robotics Lab");
        room.OpenToOrg.ShouldBeTrue();
        room.GroupId.ShouldBeNull();
        room.Archived.ShouldBeTrue();
        room.People.ShouldContain(fam.Jeff);
        room.People.ShouldContain(fam.Amanda);

        var audits = await q.Query<RoomAudit>().Where(a => a.RoomId == createdRoomId).ToListAsync();
        audits.Select(a => a.Kind).ShouldContain(RoomEventKind.Created);
        audits.Select(a => a.Kind).ShouldContain(RoomEventKind.Renamed);
        audits.Select(a => a.Kind).ShouldContain(RoomEventKind.PeopleChanged);
        audits.Select(a => a.Kind).ShouldContain(RoomEventKind.Archived);
    }

    [Fact]
    public async Task admin_manage_group_creates_updates_and_deletes_with_approval()
    {
        var fam = await f.FamilyAsync();
        await f.EnablePluginsAsync(fam.Jeff, "github");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var registry = f.Host.Services.GetRequiredService<ToolRegistry>();
        registry.TryGet(AdminManageGroupTool.Name, out var groupTool).ShouldBeTrue();

        await using var scope = f.Host.Services.CreateAsyncScope();
        var adminTurn = TurnFor(orgId, fam.PJ, fam.PJThread, fam.Jeff, "jules");

        var createArgs = JsonSerializer.Serialize(new
        {
            action = "create",
            name = "Engineering",
            description = "Eng team",
            members = new[] { fam.Jeff },
            managers = new[] { fam.Jeff },
        });
        var need = await groupTool.ApprovalNeededAsync(new ToolCall("g1", AdminManageGroupTool.Name, createArgs), adminTurn, scope.ServiceProvider, CancellationToken.None);
        need.ShouldNotBeNull().Failure.ShouldBeNull();
        need.TurnKey.ShouldBeNull();
        need.StandingKey.ShouldBeNull();

        var createRes = await groupTool.InvokeAsync(new ToolCall("g1", AdminManageGroupTool.Name, createArgs), adminTurn, scope.ServiceProvider, CancellationToken.None);
        createRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
        var groupId = JsonDocument.Parse(createRes.Content).RootElement.GetProperty("group_id").GetGuid();

        var updateArgs = JsonSerializer.Serialize(new
        {
            action = "update",
            group_id = groupId,
            name = "Platform Engineering",
            members = new[] { fam.Jeff, fam.Amanda },
        });
        (await groupTool.InvokeAsync(new ToolCall("g2", AdminManageGroupTool.Name, updateArgs), adminTurn, scope.ServiceProvider, CancellationToken.None))
            .Outcome.ShouldBe(ToolOutcome.Succeeded);

        await using (var q = f.Host.DocumentStore().QuerySession())
        {
            var updated = await q.LoadAsync<OrgGroup>(groupId);
            updated.ShouldNotBeNull();
            updated.Name.ShouldBe("Platform Engineering");
            updated.Members.Count.ShouldBe(2);
        }

        var deleteArgs = JsonSerializer.Serialize(new { action = "delete", group_id = groupId });
        (await groupTool.InvokeAsync(new ToolCall("g3", AdminManageGroupTool.Name, deleteArgs), adminTurn, scope.ServiceProvider, CancellationToken.None))
            .Outcome.ShouldBe(ToolOutcome.Succeeded);

        await using (var q = f.Host.DocumentStore().QuerySession())
        {
            (await q.LoadAsync<OrgGroup>(groupId)).ShouldBeNull();
        }
    }

    [Fact]
    public async Task admin_manage_settings_updates_embeddings_invalidates_cache_and_updates_external_memory()
    {
        var fam = await f.FamilyAsync();
        await f.EnablePluginsAsync(fam.Jeff, "github");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var registry = f.Host.Services.GetRequiredService<ToolRegistry>();
        registry.TryGet(AdminManageSettingsTool.Name, out var settingsTool).ShouldBeTrue();

        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(new McpServer
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                Slug = "hindsight",
                Name = "Hindsight MCP",
                Transport = McpTransportKind.Http,
                Url = "https://hindsight.example.com/mcp",
                Enabled = true,
                Tools =
                [
                    new McpToolSpec("recall", "mcp_hindsight_recall", "Recall", "{}", ToolEffect.Read, true, false),
                    new McpToolSpec("retain", "mcp_hindsight_retain", "Retain", "{}", ToolEffect.Write, true, false),
                ],
            });
            await session.SaveChangesAsync();
        }

        await using var scope = f.Host.Services.CreateAsyncScope();
        var adminTurn = TurnFor(orgId, fam.PJ, fam.PJThread, fam.Jeff, "jules");

        // Reject raw secret keys
        var secretAttempt = JsonSerializer.Serialize(new { target = "embeddings", enabled = true, provider = "echo", model = "text-embedding-3-small", api_key = "sk-nope" });
        (await settingsTool.ApprovalNeededAsync(new ToolCall("s0", AdminManageSettingsTool.Name, secretAttempt), adminTurn, scope.ServiceProvider, CancellationToken.None))!
            .Failure.ShouldNotBeNull();

        // Prime DynamicEmbedder cache with disabled state, then enable via tool and verify cache invalidation
        var embedder = f.Host.Services.GetRequiredService<DynamicEmbedder>();
        (await embedder.EmbedAsync(["hello"], CancellationToken.None)).ShouldBeNull();

        var enableEmbArgs = JsonSerializer.Serialize(new
        {
            target = "embeddings",
            enabled = true,
            provider = "echo",
            model = "text-embedding-3-small",
        });
        var embNeed = await settingsTool.ApprovalNeededAsync(new ToolCall("s1", AdminManageSettingsTool.Name, enableEmbArgs), adminTurn, scope.ServiceProvider, CancellationToken.None);
        embNeed.ShouldNotBeNull().Failure.ShouldBeNull();
        embNeed.TurnKey.ShouldBeNull();
        embNeed.StandingKey.ShouldBeNull();

        var embRes = await settingsTool.InvokeAsync(new ToolCall("s1", AdminManageSettingsTool.Name, enableEmbArgs), adminTurn, scope.ServiceProvider, CancellationToken.None);
        embRes.Outcome.ShouldBe(ToolOutcome.Succeeded);

        var statusAfter = await embedder.ResolveStatusAsync(orgId, CancellationToken.None);
        statusAfter.Enabled.ShouldBeTrue();
        statusAfter.Provider.ShouldBe("echo");
        statusAfter.Model.ShouldBe("text-embedding-3-small");

        // Update external memory MCP hook
        var extMemArgs = JsonSerializer.Serialize(new
        {
            target = "external_memory",
            mode = "replace_recall",
            isolate_private_by_agent = true,
            timeout_seconds = 5,
            mcp_server_slug = "hindsight",
            mcp_recall_tool = "recall",
            mcp_recall_query_arg = "query",
            mcp_retain_tool = "retain",
            mcp_retain_text_arg = "content",
            mcp_scope_arg = "bank_id",
        });
        var extRes = await settingsTool.InvokeAsync(new ToolCall("s2", AdminManageSettingsTool.Name, extMemArgs), adminTurn, scope.ServiceProvider, CancellationToken.None);
        extRes.Outcome.ShouldBe(ToolOutcome.Succeeded);

        await using var q = f.Host.DocumentStore().QuerySession();
        var extCfg = await q.LoadAsync<ExternalMemoryConfig>(orgId);
        extCfg.ShouldNotBeNull();
        extCfg.ProviderKind.ShouldBe(ExternalMemoryProviderKind.Mcp);
        extCfg.Mode.ShouldBe(ExternalMemoryMode.ReplaceRecall);
        extCfg.IsolatePrivateByAgent.ShouldBeTrue();
        extCfg.TimeoutSeconds.ShouldBe(5);
        extCfg.McpServerSlug.ShouldBe("hindsight");
        extCfg.McpRecallTool.ShouldBe("recall");
        extCfg.McpRetainTool.ShouldBe("retain");
    }
}
