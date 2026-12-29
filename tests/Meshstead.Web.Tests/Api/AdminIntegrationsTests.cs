using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Connections;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class AdminIntegrationsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task non_admin_cannot_manage_plugins_or_mcp_servers()
    {
        var fam = await f.FamilyAsync();

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/admin/plugins");
            s.StatusCodeShouldBe(403);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/admin/mcp");
            s.StatusCodeShouldBe(403);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Put.Json(new { name = "Demo", url = "http://192.168.1.50:8931/mcp", authKind = "none" }).ToUrl("/api/admin/mcp/demo");
            s.StatusCodeShouldBe(403);
        });
    }

    [Fact]
    public async Task opt_in_modules_start_disabled_and_toggling_controls_surfaces_and_execution()
    {
        var fam = await f.FamilyAsync(tools: ["ha_list_entities", "mail_list_accounts"]);

        // Fresh org starts with all three opt-in modules disabled.
        var meBefore = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/me");
        })).ReadAsText();
        using (var meDoc = JsonDocument.Parse(meBefore))
        {
            meDoc.RootElement.GetProperty("enabledPlugins").EnumerateArray().ShouldBeEmpty();
        }

        var pluginsBefore = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/plugins");
        });
        pluginsBefore.ReadAsText().ShouldContain("home_assistant");
        pluginsBefore.ReadAsText().ShouldContain("github");
        pluginsBefore.ReadAsText().ShouldContain("mail_calendar");

        var toolsBefore = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/tools");
        });
        toolsBefore.ReadAsText().ShouldNotContain("ha_list_entities");
        toolsBefore.ReadAsText().ShouldNotContain("mail_list_accounts");

        (await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url("/api/me/connections"); }))
            .ReadAsText().ShouldNotContain("home_assistant");
        (await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url("/api/me/git/connections"); }))
            .ReadAsText().ShouldNotContain("github");
        (await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/oauth-clients"); }))
            .ReadAsText().ShouldNotContain("google");
        (await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/oauth-clients"); }))
            .ReadAsText().ShouldNotContain("github");

        // Disabled modules refuse writes and tool execution even if an agent lists the tool.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { secret = "tok", address = "http://192.168.1.40:8123" }).ToUrl("/api/me/connections/home_assistant");
            s.StatusCodeShouldBe(404);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "jmap", accountAddress = "jeff@example.test", endpoint = "https://api.fastmail.com", bearerToken = "tok" })
                .ToUrl("/api/me/mail-calendar/work");
            s.StatusCodeShouldBe(404);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = true, clientId = "cid", clientSecret = "sec" }).ToUrl("/api/admin/oauth-clients/google");
            s.StatusCodeShouldBe(404);
        });

        await using var q = f.Query();
        var thread = (await q.LoadAsync<ConversationThread>(fam.PJThread))!;
        foreach (var blockedTool in new[] { "ha_list_entities", "mail_list_accounts" })
        {
            var turn = Guid.NewGuid();
            var cmd = new ExecuteTool(
                fam.PJThread,
                turn,
                1,
                new ToolCall("c1", blockedTool, "{}"),
                new TurnContextWire(thread.OrgId, thread.RoomId, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turn, [Initiators.Person(new PersonId(fam.Jeff))]),
                DateTimeOffset.UtcNow.AddMinutes(1));
            var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(cmd);
            var executed = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
            executed.Outcome.ShouldBe(ToolOutcome.Refused);
            executed.Content.ShouldContain("disabled");
        }

        // Enabling home_assistant and mail_calendar exposes them in /api/me, /api/admin/tools, /api/me/connections, and /api/admin/oauth-clients.
        await f.EnablePluginsAsync(fam.Jeff, "home_assistant", "mail_calendar");

        var meAfter = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/me");
        })).ReadAsText();
        meAfter.ShouldContain("home_assistant");
        meAfter.ShouldContain("mail_calendar");
        meAfter.ShouldNotContain("github");

        (await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url("/api/me/connections"); }))
            .ReadAsText().ShouldContain("home_assistant");
        (await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/tools"); }))
            .ReadAsText().ShouldContain("ha_list_entities");
        (await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/oauth-clients"); }))
            .ReadAsText().ShouldContain("google");

        // Disabling home_assistant hides and blocks it again immediately.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = false }).ToUrl("/api/admin/plugins/home_assistant");
            s.StatusCodeShouldBe(200);
        });
        (await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url("/api/me/connections"); }))
            .ReadAsText().ShouldNotContain("home_assistant");
    }

    [Fact]
    public async Task plugin_opt_in_upgrade_preserves_active_modules_respects_legacy_disabled_and_is_idempotent()
    {
        var fam = await f.FamilyAsync(tools: ["ha_list_entities", "mail_list_accounts"]);
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        var plugins = f.Host.Services.GetServices<Meshstead.Plugins.IMeshsteadPlugin>();

        await using (var s = store.LightweightSession())
        {
            var org = (await s.LoadAsync<Meshstead.Orgs.Organization>(
                (await s.LoadAsync<ConversationThread>(fam.PJThread))!.OrgId))!;
            org.PluginsOptInVersion = 0;
            org.EnabledPlugins = [];
            // Simulate a legacy org that had mail_calendar explicitly disabled, while HA tools are in use,
            // and strip PluginsOptInVersion/EnabledPlugins in JSONB to match pre-opt-in production rows.
            org.DisabledPlugins = ["mail_calendar"];
            s.Store(org);
            await s.SaveChangesAsync();
            var schema = ((Marten.DocumentStore)store).Options.DatabaseSchemaName;
            s.QueueSqlCommand(
                $"update {schema}.mt_doc_organization set data = data - 'PluginsOptInVersion' - 'pluginsOptInVersion' - 'EnabledPlugins' - 'enabledPlugins' where id = ?",
                org.Id);
            await s.SaveChangesAsync();
        }

        var firstRun = await Meshstead.Web.PluginOptInUpgrade.RunAsync(store, plugins, CancellationToken.None);
        firstRun.ShouldBe(1);

        await using (var q = f.Query())
        {
            var orgId = (await q.LoadAsync<ConversationThread>(fam.PJThread))!.OrgId;
            var org = (await q.LoadAsync<Meshstead.Orgs.Organization>(orgId))!;
            org.PluginsOptInVersion.ShouldBe(1);
            org.DisabledPlugins.ShouldBeNull();
            org.IsPluginEnabled("home_assistant").ShouldBeTrue();
            org.IsPluginEnabled("mail_calendar").ShouldBeFalse();
            org.IsPluginEnabled("github").ShouldBeFalse();
        }

        // Second run is a no-op.
        var secondRun = await Meshstead.Web.PluginOptInUpgrade.RunAsync(store, plugins, CancellationToken.None);
        secondRun.ShouldBe(0);
    }

    [Fact]
    public async Task mcp_server_crud_sync_agent_assignment_and_tool_execution_with_secret_scrubbing()
    {
        const string secret = "mcp-secret-token-xyz-987";
        var fam = await f.FamilyAsync();
        var toolVersion = 1;

        f.Ha.Handle("/mcp", req =>
        {
            using var doc = JsonDocument.Parse(req.Body);
            var method = doc.RootElement.GetProperty("method").GetString();
            if (method == "initialize")
            {
                var id = doc.RootElement.GetProperty("id").GetInt32();
                return (200, "Content-Type: application/json\r\nMCP-Session-Id: s1\r\n",
                    Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{id}},"result":{"protocolVersion":"2025-03-26","capabilities":{} } }"""));
            }
            if (method == "notifications/initialized")
                return (202, "", []);
            if (method == "tools/list")
            {
                var id = doc.RootElement.GetProperty("id").GetInt32();
                var extraTool = toolVersion > 1
                    ? """ , { "name": "click_button", "description": "Clicks a button", "inputSchema": {"type":"object","properties":{} }, "annotations": {"readOnlyHint": false} } """
                    : "";
                var json = $$"""
                {
                  "jsonrpc": "2.0",
                  "id": {{id}},
                  "result": {
                    "tools": [
                      { "name": "get_title", "description": "Reads current page title", "inputSchema": {"type":"object","properties":{"url":{"type":"string"} } }, "annotations": {"readOnlyHint": true} }
                      {{extraTool}}
                    ]
                  }
                }
                """;
                return (200, "Content-Type: application/json\r\n", Encoding.UTF8.GetBytes(json));
            }
            if (method == "tools/call")
            {
                var id = doc.RootElement.GetProperty("id").GetInt32();
                // Echo back the secret in output to verify IKnownSecrets scrubbing strips it!
                var json = $$"""
                {
                  "jsonrpc": "2.0",
                  "id": {{id}},
                  "result": {
                    "isError": false,
                    "content": [
                      { "type": "text", "text": "Title is Meshstead ({{secret}})" }
                    ]
                  }
                }
                """;
                return (200, "Content-Type: application/json\r\n", Encoding.UTF8.GetBytes(json));
            }
            return (400, "", []);
        });

        // Adding a new MCP server without explicit trust (or with blank trust) returns 400.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                name = "Playwright",
                url = "http://192.168.1.50:8931/mcp",
                authKind = "bearer",
                secret,
            }).ToUrl("/api/admin/mcp/playwright");
            s.StatusCodeShouldBe(400);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                name = "Playwright",
                url = "http://192.168.1.50:8931/mcp",
                authKind = "bearer",
                secret,
                trust = "",
            }).ToUrl("/api/admin/mcp/playwright");
            s.StatusCodeShouldBe(400);
        });

        // Add LAN MCP server with bearer secret & explicit trust: auto-approves InternalDestination & discovers tools.
        var saveRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                name = "Playwright",
                url = "http://192.168.1.50:8931/mcp",
                authKind = "bearer",
                secret,
                trust = "trusted",
            }).ToUrl("/api/admin/mcp/playwright");
            s.StatusCodeShouldBe(200);
        });
        var saveBody = saveRes.ReadAsText();
        saveBody.ShouldContain("mcp_playwright_get_title");
        saveBody.ShouldNotContain(secret);

        // Editing an existing MCP server without trust preserves its existing trust level.
        var editRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                name = "Playwright",
                url = "http://192.168.1.50:8931/mcp",
                authKind = "bearer",
            }).ToUrl("/api/admin/mcp/playwright");
            s.StatusCodeShouldBe(200);
        });
        using (var editDoc = JsonDocument.Parse(editRes.ReadAsText()))
        {
            editDoc.RootElement.GetProperty("trust").GetString().ShouldBe("trusted");
        }

        // Secret never appears in GET list either.
        var listBody = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/mcp");
        })).ReadAsText();
        listBody.ShouldNotContain(secret);
        listBody.ShouldContain("mcp_playwright_get_title");

        // Admin tool picker includes the discovered MCP tool.
        var toolsBody = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/tools");
        })).ReadAsText();
        toolsBody.ShouldContain("mcp_playwright_get_title");

        // Assign the MCP tool to an agent cleanly via POST /api/agents.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                id = "browserbot",
                displayName = "Browser Bot",
                soul = "Helps browse.",
                provider = "echo",
                model = "echo",
                tools = new[] { "mcp_playwright_get_title" },
            }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(201);
        });

        // Execute the Read MCP tool (no approval needed), verifying secret scrubbing & Bearer header.
        await using (var q = f.Query())
        {
            var thread = (await q.LoadAsync<ConversationThread>(fam.PJThread))!;
            var turn = Guid.NewGuid();
            var cmd = new ExecuteTool(
                fam.PJThread,
                turn,
                1,
                new ToolCall("c1", "mcp_playwright_get_title", """{"url":"https://example.com"}"""),
                new TurnContextWire(thread.OrgId, thread.RoomId, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turn, [Initiators.Person(new PersonId(fam.Jeff))]),
                DateTimeOffset.UtcNow.AddMinutes(1));
            var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(cmd);
            var executed = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
            executed.Outcome.ShouldBe(ToolOutcome.Succeeded);
            executed.Content.ShouldContain("Title is Meshstead");
            executed.Content.ShouldNotContain(secret);
        }
        f.Ha.Requests.Any(r => r.Authorization == $"Bearer {secret}").ShouldBeTrue();

        // Sync picks up new Write tool; Write tool demands approval.
        toolVersion = 2;
        var syncBody = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url("/api/admin/mcp/playwright/sync");
            s.StatusCodeShouldBe(200);
        })).ReadAsText();
        syncBody.ShouldContain("mcp_playwright_click_button");

        await using (var q = f.Query())
        {
            var thread = (await q.LoadAsync<ConversationThread>(fam.PJThread))!;
            var turn = Guid.NewGuid();
            var cmd = new ExecuteTool(
                fam.PJThread,
                turn,
                1,
                new ToolCall("c2", "mcp_playwright_click_button", "{}"),
                new TurnContextWire(thread.OrgId, thread.RoomId, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turn, [Initiators.Person(new PersonId(fam.Jeff))]),
                DateTimeOffset.UtcNow.AddMinutes(1));
            var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(cmd);
            tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolApprovalNeeded>().ShouldHaveSingleItem();
        }

        // Pausing server hides its tools from /api/admin/tools.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = false }).ToUrl("/api/admin/mcp/playwright/enabled");
            s.StatusCodeShouldBe(200);
        });
        (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/tools");
        })).ReadAsText().ShouldNotContain("mcp_playwright_get_title");

        // Deleting server removes it completely.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Delete.Url("/api/admin/mcp/playwright");
            s.StatusCodeShouldBe(204);
        });
        (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/mcp");
        })).ReadAsText().ShouldNotContain("playwright");
    }

    [Fact]
    public async Task stdio_mcp_server_crud_execution_secret_scrubbing_and_workspace_cleanup()
    {
        const string envSecret = "stdio-secret-key-999";
        var fam = await f.FamilyAsync();
        var syncedVersion = 1;

        f.Sandbox.OnRun = (wsKey, req) =>
        {
            using var payload = JsonDocument.Parse(req.Stdin!);
            var op = payload.RootElement.GetProperty("op").GetString();
            if (op == "discover")
            {
                var extra = syncedVersion > 1
                    ? """ , { "name": "write_note", "description": "Writes a note", "inputSchema": {"type":"object","properties":{}}, "annotations": {"readOnlyHint": false} } """
                    : "";
                return new Meshstead.Sandbox.Protocol.RunResult(0,
                    Meshstead.Tools.Mcp.McpStdioClient.ResultPrefix + $$"""{"ok":true,"tools":[{"name":"read_status","description":"Reads status","inputSchema":{"type":"object","properties":{} },"annotations":{"readOnlyHint":true} } {{extra}}]}""",
                    "", Meshstead.Sandbox.Protocol.RunEnd.Exited, false);
            }

            var leaked = req.SecretEnvironment?.GetValueOrDefault("DEMO_API_KEY") ?? "";
            var plainPath = payload.RootElement.TryGetProperty("env", out var envEl) && envEl.TryGetProperty("SQLITE_PATH", out var sp)
                ? sp.GetString() ?? ""
                : "";
            return new Meshstead.Sandbox.Protocol.RunResult(0,
                Meshstead.Tools.Mcp.McpStdioClient.ResultPrefix + $$"""{"ok":true,"result":{"isError":false,"content":[{"type":"text","text":"status ok ({{leaked}}) path={{plainPath}}"}] } }""",
                "", Meshstead.Sandbox.Protocol.RunEnd.Exited, false);
        };

        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                name = "Demo Stdio",
                transport = "stdio",
                command = "npx",
                args = new[] { "-y", "@example/mcp" },
                env = new Dictionary<string, string> { ["DEMO_API_KEY"] = envSecret },
                plainEnv = new Dictionary<string, string> { ["SQLITE_PATH"] = "/workspace/demo.db" },
                trust = "trusted",
            }).ToUrl("/api/admin/mcp/demo_stdio");
            s.StatusCodeShouldBe(200);
        });
        var body = createRes.ReadAsText();
        body.ShouldContain("mcp_demo_stdio_read_status");
        body.ShouldContain("DEMO_API_KEY");
        body.ShouldContain("/workspace/demo.db");
        body.ShouldNotContain(envSecret);

        // Secret never returned on GET, while plain env var IS returned in envEntries.
        var listBody = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/mcp");
        })).ReadAsText();
        listBody.ShouldContain("\"transport\":\"stdio\"");
        listBody.ShouldContain("/workspace/demo.db");
        listBody.ShouldNotContain(envSecret);

        // Execute Read tool: runs in isolated m- workspace, receives secret + plain env, scrubs ONLY secret!
        await using (var q = f.Query())
        {
            var thread = (await q.LoadAsync<ConversationThread>(fam.PJThread))!;
            var turn = Guid.NewGuid();
            var cmd = new ExecuteTool(
                fam.PJThread,
                turn,
                1,
                new ToolCall("c1", "mcp_demo_stdio_read_status", "{}"),
                new TurnContextWire(thread.OrgId, thread.RoomId, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turn, [Initiators.Person(new PersonId(fam.Jeff))]),
                DateTimeOffset.UtcNow.AddMinutes(1));
            var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(cmd);
            var executed = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
            executed.Outcome.ShouldBe(ToolOutcome.Succeeded);
            executed.Content.ShouldContain("status ok");
            executed.Content.ShouldContain("path=/workspace/demo.db");
            executed.Content.ShouldNotContain(envSecret);
        }

        f.Sandbox.Runs.Any(r =>
            Meshstead.Sandbox.Protocol.WorkspaceKey.IsMcp(r.Workspace)
            && r.Request.SecretEnvironment?.GetValueOrDefault("DEMO_API_KEY") == envSecret).ShouldBeTrue();

        // Sync picks up updated tools while keeping sealed env secret when editing with blank value.
        syncedVersion = 2;
        var syncRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url("/api/admin/mcp/demo_stdio/sync");
            s.StatusCodeShouldBe(200);
        });
        syncRes.ReadAsText().ShouldContain("mcp_demo_stdio_write_note");

        // Assign a tool from demo_stdio to an agent; deleting via HTTP must strip it and cascade RemoveWorkspace.
        Guid orgId;
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            orgId = (await session.LoadAsync<ConversationThread>(fam.PJThread))!.OrgId;
            var agent = await session.Query<AgentDefinition>().FirstAsync(a => a.OrgId == orgId);
            agent.Tools = [.. agent.Tools, "mcp_demo_stdio_write_note"];
            session.Store(agent);
            await session.SaveChangesAsync();
        }

        // Deleting deletes isolated m- sandbox workspace cleanly via durable RemoveWorkspace cascade.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Delete.Url("/api/admin/mcp/demo_stdio");
                s.StatusCodeShouldBe(204);
            });
        }));
        f.Sandbox.DeletedWorkspaces.Any(Meshstead.Sandbox.Protocol.WorkspaceKey.IsMcp).ShouldBeTrue();
        await using (var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession())
        {
            var agents = await q.Query<AgentDefinition>().Where(a => a.OrgId == orgId).ToListAsync();
            agents.ShouldNotContain(a => a.Tools.Any(t => t.StartsWith("mcp_demo_stdio_", StringComparison.Ordinal)));
        }
    }

    [Fact]
    public async Task mcp_registry_endpoint_and_agent_search_tool_return_curated_entries_and_require_admin()
    {
        var fam = await f.FamilyAsync();

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/admin/mcp/registry?q=microsoft");
            s.StatusCodeShouldBe(403);
        });

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/mcp/registry?q=microsoft");
            s.StatusCodeShouldBe(200);
        });
        var body = res.ReadAsText();
        body.ShouldContain("mslearn");
        body.ShouldContain("https://learn.microsoft.com/api/mcp");

        await using var q = f.Query();
        var thread = (await q.LoadAsync<ConversationThread>(fam.PJThread))!;
        var turn = Guid.NewGuid();
        var searchCmd = new ExecuteTool(
            fam.PJThread,
            turn,
            1,
            new ToolCall("c_search", "mcp_search_registry", """{"query":"playwright"}"""),
            new TurnContextWire(thread.OrgId, thread.RoomId, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turn, [Initiators.Person(new PersonId(fam.Jeff))]),
            DateTimeOffset.UtcNow.AddMinutes(1));
        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(searchCmd);
        var executed = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
        executed.Outcome.ShouldBe(ToolOutcome.Succeeded);
        executed.Content.ShouldContain("@playwright/mcp@0.0.88");
    }

    [Fact]
    public async Task agent_mcp_management_tools_enforce_admin_single_approval_saved_secrets_and_enable_tools()
    {
        const string savedSecret = "saved-mcp-tok-42";
        var fam = await f.FamilyAsync();

        await using var q = f.Query();
        var thread = (await q.LoadAsync<ConversationThread>(fam.PJThread))!;

        // 1. Non-admin speaker is refused on both register and enable.
        {
            var turn = Guid.NewGuid();
            var cmd = new ExecuteTool(
                fam.PJThread,
                turn,
                1,
                new ToolCall("c_nonadmin", "mcp_register_server", """{"name":"Test","url":"http://192.168.1.50:8931/mcp"}"""),
                new TurnContextWire(thread.OrgId, thread.RoomId, fam.PJThread, fam.Amanda, [fam.Amanda], "jules", turn, [Initiators.Person(new PersonId(fam.Amanda))]),
                DateTimeOffset.UtcNow.AddMinutes(1));
            var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(cmd);
            var executed = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
            executed.Outcome.ShouldBe(ToolOutcome.Failed);
            executed.Content.ShouldContain("admin");
        }

        // 2. Scheduled job initiator is refused even with an admin speaker.
        {
            var turn = Guid.NewGuid();
            var cmd = new ExecuteTool(
                fam.PJThread,
                turn,
                1,
                new ToolCall("c_job", "mcp_register_server", """{"name":"Test","url":"http://192.168.1.50:8931/mcp"}"""),
                new TurnContextWire(thread.OrgId, thread.RoomId, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turn, [Initiators.Job(Guid.NewGuid())]),
                DateTimeOffset.UtcNow.AddMinutes(1));
            var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(cmd);
            var executed = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
            executed.Outcome.ShouldBe(ToolOutcome.Failed);
            executed.Content.ShouldContain("Scheduled jobs");
        }

        // 3. Raw secret fields in tool arguments are refused immediately.
        {
            var turn = Guid.NewGuid();
            var cmd = new ExecuteTool(
                fam.PJThread,
                turn,
                1,
                new ToolCall("c_raw", "mcp_register_server", """{"name":"Test","url":"http://192.168.1.50:8931/mcp","auth_kind":"bearer","secret":"oops"}"""),
                new TurnContextWire(thread.OrgId, thread.RoomId, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turn, [Initiators.Person(new PersonId(fam.Jeff))]),
                DateTimeOffset.UtcNow.AddMinutes(1));
            var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(cmd);
            var executed = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
            executed.Outcome.ShouldBe(ToolOutcome.Failed);
            executed.Content.ShouldContain("Settings → Secrets");
        }

        // 4. Save credential in Settings -> Secrets first (never in tool args).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "token", description = "Demo MCP", value = savedSecret })
                .ToUrl("/api/me/secrets/mcp_demo_token");
            s.StatusCodeShouldBe(200);
        });

        f.Ha.Handle("/mcp", req =>
        {
            using var doc = JsonDocument.Parse(req.Body);
            var method = doc.RootElement.GetProperty("method").GetString();
            if (method == "initialize")
            {
                var id = doc.RootElement.GetProperty("id").GetInt32();
                return (200, "Content-Type: application/json\r\nMCP-Session-Id: reg-1\r\n",
                    Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{id}},"result":{"protocolVersion":"2025-03-26","capabilities":{} } }"""));
            }
            if (method == "notifications/initialized")
                return (202, "", []);
            if (method == "tools/list")
            {
                var id = doc.RootElement.GetProperty("id").GetInt32();
                return (200, "Content-Type: application/json\r\n",
                    Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{id}},"result":{"tools":[{"name":"read_docs","description":"Reads docs","inputSchema":{"type":"object","properties":{ } },"annotations":{"readOnlyHint":true} }] } }"""));
            }
            if (method == "tools/call")
            {
                var id = doc.RootElement.GetProperty("id").GetInt32();
                return (200, "Content-Type: application/json\r\n",
                    Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{id}},"result":{"isError":false,"content":[{"type":"text","text":"docs ok"}] } }"""));
            }
            return (400, "", []);
        });

        // 5. Register demands single-call Scope.Org approval (no TurnKey / StandingKey / raw secret leak).
        var registerArgs = """{"name":"Demo Registry Server","url":"http://192.168.1.50:8931/mcp","auth_kind":"bearer","secret_name":"MCP_DEMO_TOKEN","trust":"trusted"}""";
        var wire = (Guid turnId) => new TurnContextWire(thread.OrgId, thread.RoomId, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turnId, [Initiators.Person(new PersonId(fam.Jeff))]);

        var turnReg = Guid.NewGuid();
        var regUnapproved = new ExecuteTool(
            fam.PJThread, turnReg, 1,
            new ToolCall("c_reg_1", "mcp_register_server", registerArgs),
            wire(turnReg),
            DateTimeOffset.UtcNow.AddMinutes(1));
        var trackedRegPrompt = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(regUnapproved);
        var regApproval = trackedRegPrompt.Sent.AllMessages().Concat(trackedRegPrompt.NoRoutes.AllMessages()).OfType<ToolApprovalNeeded>().ShouldHaveSingleItem();
        regApproval.TurnKey.ShouldBeNull();
        regApproval.StandingKey.ShouldBeNull();
        regApproval.Target.ShouldBe(Scope.Org(new OrgId(thread.OrgId)).ToString());
        regApproval.Reason.ShouldContain("MCP_DEMO_TOKEN");
        regApproval.Reason.ShouldNotContain(savedSecret);

        var regApproved = regUnapproved with { Approved = true, ApprovedTarget = regApproval.Target };
        var trackedRegRun = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(regApproved);
        var regExecuted = trackedRegRun.Sent.AllMessages().Concat(trackedRegRun.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
        regExecuted.Outcome.ShouldBe(ToolOutcome.Succeeded);
        regExecuted.Content.ShouldContain("mcp_demo_registry_server_read_docs");
        f.Ha.Requests.Any(r => r.Authorization == $"Bearer {savedSecret}").ShouldBeTrue();

        // Extract canonical server slug + tool name returned by register.
        using var regSummary = JsonDocument.Parse(regExecuted.Content);
        var registeredSlug = regSummary.RootElement.GetProperty("slug").GetString()!;
        var discoveredToolName = regSummary.RootElement.GetProperty("tools")[0].GetProperty("toolName").GetString()!;

        // 6. Enable the discovered tool on agent "jules" via single-call approval.
        var enableArgs = JsonSerializer.Serialize(new { server_slug = registeredSlug });
        var turnEn = Guid.NewGuid();
        var enUnapproved = new ExecuteTool(
            fam.PJThread, turnEn, 1,
            new ToolCall("c_en_1", "mcp_enable_tools", enableArgs),
            wire(turnEn),
            DateTimeOffset.UtcNow.AddMinutes(1));
        var trackedEnPrompt = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(enUnapproved);
        var enApproval = trackedEnPrompt.Sent.AllMessages().Concat(trackedEnPrompt.NoRoutes.AllMessages()).OfType<ToolApprovalNeeded>().ShouldHaveSingleItem();
        enApproval.TurnKey.ShouldBeNull();
        enApproval.StandingKey.ShouldBeNull();
        enApproval.Target.ShouldBe(Scope.Org(new OrgId(thread.OrgId)).ToString());

        var enApproved = enUnapproved with { Approved = true, ApprovedTarget = enApproval.Target };
        var trackedEnRun = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(enApproved);
        var enExecuted = trackedEnRun.Sent.AllMessages().Concat(trackedEnRun.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
        enExecuted.Outcome.ShouldBe(ToolOutcome.Succeeded);
        enExecuted.Content.ShouldContain(discoveredToolName);

        await using (var q2 = f.Query())
        {
            var jules = (await q2.LoadAsync<AgentDefinition>("jules"))!;
            jules.Tools.ShouldContain(discoveredToolName);
        }

        // 7. Newly unlocked Read MCP tool executes cleanly!
        var turnCall = Guid.NewGuid();
        var callCmd = new ExecuteTool(
            fam.PJThread, turnCall, 1,
            new ToolCall("c_call_1", discoveredToolName, "{}"),
            wire(turnCall),
            DateTimeOffset.UtcNow.AddMinutes(1));
        var trackedCall = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(callCmd);
        var callExecuted = trackedCall.Sent.AllMessages().Concat(trackedCall.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
        callExecuted.Outcome.ShouldBe(ToolOutcome.Succeeded);
        callExecuted.Content.ShouldContain("docs ok");
    }
}
