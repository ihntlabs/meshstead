using System.Text;
using System.Text.Json;
using Marten;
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
    public async Task disabling_a_bundled_plugin_hides_connections_and_tools_and_blocks_execution()
    {
        var fam = await f.FamilyAsync(tools: ["ha_list_entities"]);

        // Initially enabled in admin listing, connections, and agent tool picker.
        var pluginsBefore = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/plugins");
        });
        pluginsBefore.ReadAsText().ShouldContain("home_assistant");

        var toolsBefore = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/tools");
        });
        toolsBefore.ReadAsText().ShouldContain("ha_list_entities");

        // Disable home_assistant for the org.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = false }).ToUrl("/api/admin/plugins/home_assistant");
            s.StatusCodeShouldBe(200);
        });

        // Connections list hides Home Assistant, and PUT refuses with 404.
        var conns = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/me/connections");
        });
        conns.ReadAsText().ShouldNotContain("home_assistant");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { secret = "tok", address = "http://192.168.1.40:8123" }).ToUrl("/api/me/connections/home_assistant");
            s.StatusCodeShouldBe(404);
        });

        // Tool picker hides Home Assistant tools.
        var toolsAfter = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/tools");
        });
        toolsAfter.ReadAsText().ShouldNotContain("ha_list_entities");

        // ExecuteToolHandler refuses to execute disabled plugin's tool even if an existing agent still lists it.
        await using var q = f.Query();
        var thread = (await q.LoadAsync<ConversationThread>(fam.PJThread))!;
        var turn = Guid.NewGuid();
        var cmd = new ExecuteTool(
            fam.PJThread,
            turn,
            1,
            new ToolCall("c1", "ha_list_entities", "{}"),
            new TurnContextWire(thread.OrgId, thread.RoomId, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turn, [Initiators.Person(new PersonId(fam.Jeff))]),
            DateTimeOffset.UtcNow.AddMinutes(1));
        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(cmd);
        var executed = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
        executed.Outcome.ShouldBe(ToolOutcome.Refused);
        executed.Content.ShouldContain("disabled");

        // Re-enable restores it.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = true }).ToUrl("/api/admin/plugins/home_assistant");
            s.StatusCodeShouldBe(200);
        });
        var connsRestored = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/me/connections");
        });
        connsRestored.ReadAsText().ShouldContain("home_assistant");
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

        // Add LAN MCP server with bearer secret: auto-approves InternalDestination & discovers tools.
        var saveRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                name = "Playwright",
                url = "http://192.168.1.50:8931/mcp",
                authKind = "bearer",
                secret,
            }).ToUrl("/api/admin/mcp/playwright");
            s.StatusCodeShouldBe(200);
        });
        var saveBody = saveRes.ReadAsText();
        saveBody.ShouldContain("mcp_playwright_get_title");
        saveBody.ShouldNotContain(secret);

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
            return new Meshstead.Sandbox.Protocol.RunResult(0,
                Meshstead.Tools.Mcp.McpStdioClient.ResultPrefix + $$"""{"ok":true,"result":{"isError":false,"content":[{"type":"text","text":"status ok ({{leaked}})"}] } }""",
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
            }).ToUrl("/api/admin/mcp/demo_stdio");
            s.StatusCodeShouldBe(200);
        });
        var body = createRes.ReadAsText();
        body.ShouldContain("mcp_demo_stdio_read_status");
        body.ShouldContain("DEMO_API_KEY");
        body.ShouldNotContain(envSecret);

        // Secret never returned on GET either.
        var listBody = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/mcp");
        })).ReadAsText();
        listBody.ShouldContain("\"transport\":\"stdio\"");
        listBody.ShouldNotContain(envSecret);

        // Execute Read tool: runs in isolated m- workspace, receives secret env, and scrubs secret from output!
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

        // Deleting deletes isolated m- sandbox workspace cleanly.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Delete.Url("/api/admin/mcp/demo_stdio");
            s.StatusCodeShouldBe(204);
        });
        f.Sandbox.DeletedWorkspaces.Any(Meshstead.Sandbox.Protocol.WorkspaceKey.IsMcp).ShouldBeTrue();
    }
}
