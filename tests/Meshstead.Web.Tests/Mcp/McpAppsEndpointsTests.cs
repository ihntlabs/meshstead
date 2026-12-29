using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Meshstead.UiCards;
using Meshstead.Web.Admin;
using Meshstead.Web.Chat;
using Meshstead.Web.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Meshstead.Web.Tests.Mcp;

[Collection("meshstead")]
public class McpAppsEndpointsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task list_thread_ui_parts_returns_visible_ui_card_and_mcp_app_parts_in_order_and_blocks_non_members()
    {
        var fam = await f.FamilyAsync();
        var now = f.Clock.GetUtcNow();
        var turnId = Guid.NewGuid();
        var roomScope = Scope.Room(new RoomId(fam.G)).ToString();
        var jeffOnlyScope = Scope.Person(new PersonId(fam.Jeff)).ToString();

        var card1 = CreateCard("Sprint Velocity", "42 pts");
        var cardPrivate = CreateCard("Jeff Private KPI", "$99k");
        var appData = McpAppPartData.CreateValidated(
            serverId: Guid.NewGuid(),
            serverSlug: "analytics",
            serverName: "Analytics MCP",
            remoteToolName: "open_dashboard",
            resourceUri: "ui://analytics/dashboard.html",
            title: "Analytics Dashboard",
            artifactId: ArtifactIds.New(),
            mimeType: McpAppPartData.DefaultMimeType,
            csp: new McpAppCsp(["https://api.example.com"], [], [], []),
            clipboardWrite: true,
            prefersBorder: true,
            toolInputJson: """{"range":"7d"}""",
            toolResultText: "Loaded 7d dashboard.",
            structuredContentJson: """{"rows":12}""",
            isError: false,
            untrusted: false)!;

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Events.Append(fam.GThread,
                new TurnPartAdded(turnId, 1, "uc-room1", TurnPartKinds.UiCard, TurnPartKinds.UiCardVersion, "c1", card1.Summary(), card1.ToJson(), roomScope, now),
                // Non-UI part (file) must be excluded
                new TurnPartAdded(turnId, 1, ArtifactIds.New(), TurnPartKinds.File, TurnPartKinds.FileVersion, "c2", "File", "{}", roomScope, now),
                // Unsupported version must be excluded
                new TurnPartAdded(turnId, 1, "uc-v2", TurnPartKinds.UiCard, 2, "c3", "Future card", card1.ToJson(), roomScope, now),
                // Malformed JSON must be excluded
                new TurnPartAdded(turnId, 1, "uc-bad", TurnPartKinds.UiCard, TurnPartKinds.UiCardVersion, "c4", "Broken", "{not json", roomScope, now),
                // Person-scoped card visible to Jeff only
                new TurnPartAdded(turnId, 2, "uc-jeff", TurnPartKinds.UiCard, TurnPartKinds.UiCardVersion, "c5", cardPrivate.Summary(), cardPrivate.ToJson(), jeffOnlyScope, now),
                // Room-scoped MCP App
                new TurnPartAdded(turnId, 3, "ma-dash1", TurnPartKinds.McpApp, TurnPartKinds.McpAppVersion, "c6", appData.Summary(), appData.ToJson(), roomScope, now));
            await session.SaveChangesAsync();
        }

        // Jeff sees all 3 visible UI parts in stream version order
        var jeffRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/threads/{fam.GThread}/ui-parts");
            s.StatusCodeShouldBe(200);
        });
        var jeffParts = (await jeffRes.ReadAsJsonAsync<List<TurnPartView>>()).ShouldNotBeNull();
        jeffParts.Select(p => p.Part.PartId).ShouldBe(["uc-room1", "uc-jeff", "ma-dash1"]);
        jeffParts[0].Seq.ShouldBeLessThan(jeffParts[1].Seq);
        jeffParts[1].Seq.ShouldBeLessThan(jeffParts[2].Seq);

        // Amanda (room member) sees room parts only, never Jeff's person-scoped card
        var amandaRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{fam.GThread}/ui-parts");
            s.StatusCodeShouldBe(200);
        });
        var amandaParts = (await amandaRes.ReadAsJsonAsync<List<TurnPartView>>()).ShouldNotBeNull();
        amandaParts.Select(p => p.Part.PartId).ShouldBe(["uc-room1", "ma-dash1"]);

        // Non-member (Gus) gets 404
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Gus);
            s.Get.Url($"/api/threads/{fam.GThread}/ui-parts");
            s.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task get_mcp_app_resource_serves_artifact_html_enforces_visibility_and_404s_when_missing()
    {
        var fam = await f.FamilyAsync();
        var now = f.Clock.GetUtcNow();
        var turnId = Guid.NewGuid();
        var roomScope = Scope.Room(new RoomId(fam.G)).ToString();
        var jeffOnlyScope = Scope.Person(new PersonId(fam.Jeff)).ToString();

        var fileStore = f.Host.Services.GetRequiredService<IArtifactFileStore>();
        var trustedArtifactId = ArtifactIds.New();
        var untrustedArtifactId = ArtifactIds.New();
        var privateArtifactId = ArtifactIds.New();
        var missingArtifactId = ArtifactIds.New();

        const string htmlDoc = "<!doctype html><html><body><h1>MCP Widget</h1></body></html>";
        await WriteHtmlAsync(fileStore, fam.GThread, trustedArtifactId, htmlDoc);
        await WriteHtmlAsync(fileStore, fam.GThread, untrustedArtifactId, "<div>Untrusted</div>");
        await WriteHtmlAsync(fileStore, fam.GThread, privateArtifactId, "<div>Private Jeff</div>");

        var trustedApp = McpAppPartData.CreateValidated(
            Guid.NewGuid(), "metrics", "Metrics Server", "show_chart", "ui://metrics/chart",
            "Chart", trustedArtifactId, McpAppPartData.DefaultMimeType,
            new McpAppCsp(["https://api.metrics.example"], ["https://cdn.metrics.example"], [], []),
            clipboardWrite: true, prefersBorder: false,
            null, null, null, isError: false, untrusted: false)!;

        var untrustedApp = McpAppPartData.CreateValidated(
            Guid.NewGuid(), "thirdparty", "Third Party", "view", "ui://thirdparty/app",
            "External App", untrustedArtifactId, McpAppPartData.DefaultMimeType,
            null, clipboardWrite: true, prefersBorder: true,
            null, null, null, isError: false, untrusted: true)!;

        var privateApp = McpAppPartData.CreateValidated(
            Guid.NewGuid(), "personal", "Personal MCP", "secret_view", "ui://personal/app",
            "Private App", privateArtifactId, McpAppPartData.DefaultMimeType,
            null, clipboardWrite: false, prefersBorder: true,
            null, null, null, isError: false, untrusted: false)!;

        var missingArtifactApp = McpAppPartData.CreateValidated(
            Guid.NewGuid(), "metrics", "Metrics Server", "missing_view", "ui://metrics/missing",
            "Missing Artifact", missingArtifactId, McpAppPartData.DefaultMimeType,
            null, clipboardWrite: false, prefersBorder: true,
            null, null, null, isError: false, untrusted: false)!;

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Events.Append(fam.GThread,
                new TurnPartAdded(turnId, 1, "ma-trusted", TurnPartKinds.McpApp, TurnPartKinds.McpAppVersion, "c1", trustedApp.Summary(), trustedApp.ToJson(), roomScope, now),
                new TurnPartAdded(turnId, 1, "ma-untrusted", TurnPartKinds.McpApp, TurnPartKinds.McpAppVersion, "c2", untrustedApp.Summary(), untrustedApp.ToJson(), roomScope, now),
                new TurnPartAdded(turnId, 1, "ma-private", TurnPartKinds.McpApp, TurnPartKinds.McpAppVersion, "c3", privateApp.Summary(), privateApp.ToJson(), jeffOnlyScope, now),
                new TurnPartAdded(turnId, 1, "ma-missing", TurnPartKinds.McpApp, TurnPartKinds.McpAppVersion, "c4", missingArtifactApp.Summary(), missingArtifactApp.ToJson(), roomScope, now));
            await session.SaveChangesAsync();
        }

        // Room member gets exact JSON contract + no-store headers
        var okRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{fam.GThread}/mcp-apps/ma-trusted/resource");
            s.StatusCodeShouldBe(200);
        });
        okRes.Context.Response.Headers.CacheControl.ToString().ShouldBe("private, no-store");
        okRes.Context.Response.Headers.XContentTypeOptions.ToString().ShouldBe("nosniff");
        var body = (await okRes.ReadAsJsonAsync<McpAppResourceResponse>()).ShouldNotBeNull();
        body.Html.ShouldBe(htmlDoc);
        body.MimeType.ShouldBe(McpAppPartData.DefaultMimeType);
        body.Csp.ShouldNotBeNull();
        body.Csp.ConnectDomains.ShouldBe(["https://api.metrics.example"]);
        body.Csp.ResourceDomains.ShouldBe(["https://cdn.metrics.example"]);
        body.ClipboardWrite.ShouldBeTrue();
        body.PrefersBorder.ShouldBeFalse();
        body.ServerName.ShouldBe("Metrics Server");
        body.Untrusted.ShouldBeFalse();

        // Untrusted app forces clipboardWrite = false
        var untrustedRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{fam.GThread}/mcp-apps/ma-untrusted/resource");
            s.StatusCodeShouldBe(200);
        });
        var untrustedBody = (await untrustedRes.ReadAsJsonAsync<McpAppResourceResponse>()).ShouldNotBeNull();
        untrustedBody.Untrusted.ShouldBeTrue();
        untrustedBody.ClipboardWrite.ShouldBeFalse();

        // Person-scoped app: visible to Jeff (200), hidden from Amanda (404)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/threads/{fam.GThread}/mcp-apps/ma-private/resource");
            s.StatusCodeShouldBe(200);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{fam.GThread}/mcp-apps/ma-private/resource");
            s.StatusCodeShouldBe(404);
        });

        // Non-member (Gus) gets 404
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Gus);
            s.Get.Url($"/api/threads/{fam.GThread}/mcp-apps/ma-trusted/resource");
            s.StatusCodeShouldBe(404);
        });

        // Missing artifact bytes -> 404 (no live fallback)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/threads/{fam.GThread}/mcp-apps/ma-missing/resource");
            s.StatusCodeShouldBe(404);
        });

        // Unknown partId -> 404
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/threads/{fam.GThread}/mcp-apps/ma-does-not-exist/resource");
            s.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task call_mcp_app_tool_gates_write_destructive_untrusted_visibility_archived_and_scrubs_secrets()
    {
        var fam = await f.FamilyAsync();
        Guid orgId;
        await using (var q = f.Query())
            orgId = (await q.LoadAsync<ConversationThread>(fam.GThread))!.OrgId;

        const string hostSecret = "meshstead-top-secret-9876543210";
        f.Secrets.Held = [hostSecret];

        f.Ha.Resolver.Answer("mcp-app.example.test", "93.184.216.34");
        var remoteCalls = new List<string>();
        f.Ha.Handle("/mcp", req =>
        {
            using var doc = JsonDocument.Parse(req.Body);
            var method = doc.RootElement.GetProperty("method").GetString();
            if (method == "initialize")
            {
                return (200, "Content-Type: application/json\r\n",
                    Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-06-18","capabilities":{},"serverInfo":{"name":"test","version":"1.0"}}}"""));
            }
            if (method == "notifications/initialized")
            {
                return (202, "", []);
            }
            if (method == "tools/call")
            {
                var toolName = doc.RootElement.GetProperty("params").GetProperty("name").GetString()!;
                remoteCalls.Add(toolName);
                var payload = $$"""
                {
                  "jsonrpc": "2.0",
                  "id": 2,
                  "result": {
                    "isError": false,
                    "content": [{"type":"text","text":"ran {{toolName}} with {{hostSecret}}"}],
                    "structuredContent": {"tool":"{{toolName}}","leaked":"prefix-{{hostSecret}}-suffix","count":7}
                  }
                }
                """;
                return (200, "Content-Type: application/json\r\n", Encoding.UTF8.GetBytes(payload));
            }
            return (400, "Content-Type: application/json\r\n", Encoding.UTF8.GetBytes("""{"error":"unexpected"}"""));
        });

        using var storeScope = f.Host.Services.CreateScope();
        var serverStore = storeScope.ServiceProvider.GetRequiredService<McpServerStore>();
        var now = f.Clock.GetUtcNow();

        var trustedPrepared = await serverStore.PrepareUpsertAsync(
            new OrgId(orgId),
            "app_srv",
            "App Server",
            "http://mcp-app.example.test/mcp",
            McpAuthKind.None,
            authHeaderName: null,
            newSecret: null,
            enabled: true,
            tools:
            [
                new McpToolSpec("get_metrics", "mcp_app_srv_get_metrics", "Read metrics", "{}", ToolEffect.Read, ReadOnlyHint: true, DestructiveHint: false, UiResourceUri: "ui://app/dash", ModelVisible: false, AppVisible: true),
                new McpToolSpec("update_item", "mcp_app_srv_update_item", "Update item", "{}", ToolEffect.Write, ReadOnlyHint: false, DestructiveHint: false, UiResourceUri: null, ModelVisible: true, AppVisible: true),
                new McpToolSpec("delete_item", "mcp_app_srv_delete_item", "Delete item", "{}", ToolEffect.Destructive, ReadOnlyHint: false, DestructiveHint: true, UiResourceUri: null, ModelVisible: true, AppVisible: true),
                new McpToolSpec("model_only", "mcp_app_srv_model_only", "Model only", "{}", ToolEffect.Read, ReadOnlyHint: true, DestructiveHint: false, UiResourceUri: null, ModelVisible: true, AppVisible: false),
                new McpToolSpec("disabled_tool", "mcp_app_srv_disabled_tool", "Disabled", "{}", ToolEffect.Read, ReadOnlyHint: true, DestructiveHint: false, UiResourceUri: null, ModelVisible: true, AppVisible: true),
            ],
            now,
            CancellationToken.None,
            McpTrustLevel.Trusted);
        trustedPrepared.Server.DisabledTools.Add("disabled_tool");

        var untrustedPrepared = await serverStore.PrepareUpsertAsync(
            new OrgId(orgId),
            "untrusted_srv",
            "Untrusted Server",
            "http://mcp-app.example.test/mcp",
            McpAuthKind.None,
            authHeaderName: null,
            newSecret: null,
            enabled: true,
            tools:
            [
                new McpToolSpec("read_widget", "mcp_untrusted_srv_read_widget", "Read widget", "{}", ToolEffect.Read, ReadOnlyHint: true, DestructiveHint: false, UiResourceUri: "ui://untrusted/widget", ModelVisible: true, AppVisible: true),
            ],
            now,
            CancellationToken.None,
            McpTrustLevel.Untrusted);

        var roomScope = Scope.Room(new RoomId(fam.G)).ToString();
        var trustedAppPart = McpAppPartData.CreateValidated(
            trustedPrepared.Server.Id, trustedPrepared.Server.Slug, trustedPrepared.Server.Name,
            "get_metrics", "ui://app/dash", "Dashboard", ArtifactIds.New(), McpAppPartData.DefaultMimeType,
            null, false, true, null, null, null, false, untrusted: false)!;
        var untrustedAppPart = McpAppPartData.CreateValidated(
            untrustedPrepared.Server.Id, untrustedPrepared.Server.Slug, untrustedPrepared.Server.Name,
            "read_widget", "ui://untrusted/widget", "Untrusted Widget", ArtifactIds.New(), McpAppPartData.DefaultMimeType,
            null, false, true, null, null, null, false, untrusted: true)!;

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            trustedPrepared.Execute(session);
            untrustedPrepared.Execute(session);
            session.Events.Append(fam.GThread,
                new TurnPartAdded(Guid.NewGuid(), 1, "ma-call-trusted", TurnPartKinds.McpApp, TurnPartKinds.McpAppVersion, "c1", trustedAppPart.Summary(), trustedAppPart.ToJson(), roomScope, now),
                new TurnPartAdded(Guid.NewGuid(), 1, "ma-call-untrusted", TurnPartKinds.McpApp, TurnPartKinds.McpAppVersion, "c2", untrustedAppPart.Summary(), untrustedAppPart.ToJson(), roomScope, now));
            await session.SaveChangesAsync();
        }

        // 0. /api/admin/tools exposes model-visible tools only (excludes app-only !ModelVisible tools)
        var adminToolsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/tools");
            s.StatusCodeShouldBe(200);
        });
        var adminToolsText = await adminToolsRes.ReadAsTextAsync();
        adminToolsText.ShouldNotContain("mcp_app_srv_get_metrics");
        adminToolsText.ShouldContain("mcp_app_srv_update_item");

        // 1. Read tool executes directly with confirmed=false and scrubs held secrets from text + structuredContent
        var readRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { toolName = "get_metrics", arguments = new { range = "7d" }, confirmed = false })
                .ToUrl($"/api/threads/{fam.GThread}/mcp-apps/ma-call-trusted/call");
            s.StatusCodeShouldBe(200);
        });
        var readText = await readRes.ReadAsTextAsync();
        readText.ShouldNotContain(hostSecret);
        var readBody = (await readRes.ReadAsJsonAsync<CallMcpAppToolResponse>()).ShouldNotBeNull();
        readBody.Status.ShouldBe("completed");
        readBody.RequiresConfirmation.ShouldBeFalse();
        readBody.ToolEffect.ShouldBe("Read");
        readBody.IsError.ShouldBeFalse();
        readBody.Content.Count.ShouldBe(1);
        readBody.Content[0].Text.ShouldNotBeNull().ShouldContain("ran get_metrics");
        readBody.StructuredContent.ShouldNotBeNull();
        readBody.StructuredContent.Value.GetProperty("tool").GetString().ShouldBe("get_metrics");
        readBody.StructuredContent.Value.GetProperty("count").GetInt32().ShouldBe(7);
        remoteCalls.ShouldBe(["get_metrics"]);

        // 2. Write tool with confirmed=false returns confirmation_required without executing
        var writeGateRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { toolName = "update_item", arguments = new { id = 1 }, confirmed = false })
                .ToUrl($"/api/threads/{fam.GThread}/mcp-apps/ma-call-trusted/call");
            s.StatusCodeShouldBe(200);
        });
        var writeGate = (await writeGateRes.ReadAsJsonAsync<CallMcpAppToolResponse>()).ShouldNotBeNull();
        writeGate.Status.ShouldBe("confirmation_required");
        writeGate.RequiresConfirmation.ShouldBeTrue();
        writeGate.ConfirmationReason.ShouldBe("Allow App Server to run update_item?");
        writeGate.ToolEffect.ShouldBe("Write");
        writeGate.Content.ShouldBeEmpty();
        remoteCalls.Count.ShouldBe(1);

        // 3. Write tool with confirmed=true executes
        var writeExecRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { toolName = "update_item", arguments = new { id = 1 }, confirmed = true })
                .ToUrl($"/api/threads/{fam.GThread}/mcp-apps/ma-call-trusted/call");
            s.StatusCodeShouldBe(200);
        });
        var writeExec = (await writeExecRes.ReadAsJsonAsync<CallMcpAppToolResponse>()).ShouldNotBeNull();
        writeExec.Status.ShouldBe("completed");
        writeExec.RequiresConfirmation.ShouldBeFalse();
        writeExec.ToolEffect.ShouldBe("Write");
        remoteCalls.ShouldBe(["get_metrics", "update_item"]);

        // 4. Destructive tool with confirmed=false requires confirmation, executes when confirmed=true
        var destructiveGateRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { toolName = "delete_item", arguments = new { id = 1 }, confirmed = false })
                .ToUrl($"/api/threads/{fam.GThread}/mcp-apps/ma-call-trusted/call");
            s.StatusCodeShouldBe(200);
        });
        var destructiveGate = (await destructiveGateRes.ReadAsJsonAsync<CallMcpAppToolResponse>()).ShouldNotBeNull();
        destructiveGate.Status.ShouldBe("confirmation_required");
        destructiveGate.ToolEffect.ShouldBe("Destructive");
        remoteCalls.Count.ShouldBe(2);

        var destructiveExecRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { toolName = "delete_item", arguments = new { id = 1 }, confirmed = true })
                .ToUrl($"/api/threads/{fam.GThread}/mcp-apps/ma-call-trusted/call");
            s.StatusCodeShouldBe(200);
        });
        (await destructiveExecRes.ReadAsJsonAsync<CallMcpAppToolResponse>())!.Status.ShouldBe("completed");
        remoteCalls.Count.ShouldBe(3);

        // 5. Untrusted server requires confirmation even for Read tool, then executes when confirmed=true
        var untrustedGateRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { toolName = "read_widget", arguments = new { }, confirmed = false })
                .ToUrl($"/api/threads/{fam.GThread}/mcp-apps/ma-call-untrusted/call");
            s.StatusCodeShouldBe(200);
        });
        var untrustedGate = (await untrustedGateRes.ReadAsJsonAsync<CallMcpAppToolResponse>()).ShouldNotBeNull();
        untrustedGate.Status.ShouldBe("confirmation_required");
        untrustedGate.RequiresConfirmation.ShouldBeTrue();
        untrustedGate.ToolEffect.ShouldBe("Destructive");
        remoteCalls.Count.ShouldBe(3);

        var untrustedExecRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { toolName = "read_widget", arguments = new { }, confirmed = true })
                .ToUrl($"/api/threads/{fam.GThread}/mcp-apps/ma-call-untrusted/call");
            s.StatusCodeShouldBe(200);
        });
        (await untrustedExecRes.ReadAsJsonAsync<CallMcpAppToolResponse>())!.Status.ShouldBe("completed");
        remoteCalls.Count.ShouldBe(4);

        // 6. !AppVisible tool is rejected with 403 and never executes
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { toolName = "model_only", arguments = new { }, confirmed = true })
                .ToUrl($"/api/threads/{fam.GThread}/mcp-apps/ma-call-trusted/call");
            s.StatusCodeShouldBe(403);
        });
        remoteCalls.Count.ShouldBe(4);

        // 7. Disabled tool is rejected with 400 and never executes
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { toolName = "disabled_tool", arguments = new { }, confirmed = true })
                .ToUrl($"/api/threads/{fam.GThread}/mcp-apps/ma-call-trusted/call");
            s.StatusCodeShouldBe(400);
        });
        remoteCalls.Count.ShouldBe(4);

        // 8. Non-member (Gus) gets 404
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Gus);
            s.Post.Json(new { toolName = "get_metrics", arguments = new { }, confirmed = false })
                .ToUrl($"/api/threads/{fam.GThread}/mcp-apps/ma-call-trusted/call");
            s.StatusCodeShouldBe(404);
        });

        // 9. Archived room returns 409 for member, 404 for outsider
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var room = (await session.LoadAsync<Room>(fam.G))!;
            room.ArchivedAt = now;
            session.Store(room);
            await session.SaveChangesAsync();
        }

        var archivedRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { toolName = "get_metrics", arguments = new { }, confirmed = false })
                .ToUrl($"/api/threads/{fam.GThread}/mcp-apps/ma-call-trusted/call");
            s.StatusCodeShouldBe(409);
        });
        (await archivedRes.ReadAsTextAsync()).ShouldContain(RoomAccess.ArchivedTitle);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Gus);
            s.Post.Json(new { toolName = "get_metrics", arguments = new { }, confirmed = false })
                .ToUrl($"/api/threads/{fam.GThread}/mcp-apps/ma-call-trusted/call");
            s.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task call_mcp_app_tool_blocks_oauth_in_shared_room_and_executes_in_private_room_and_stdio()
    {
        var fam = await f.FamilyAsync();
        Guid orgId;
        await using (var q = f.Query())
            orgId = (await q.LoadAsync<ConversationThread>(fam.GThread))!.OrgId;

        var jeffPrivateRoom = await f.PrivateRoomAsync(fam.Jeff);
        var jeffPrivateThread = await f.StartThreadAsync(fam.Jeff, jeffPrivateRoom);
        var amandaPrivateRoom = await f.PrivateRoomAsync(fam.Amanda);
        var amandaPrivateThread = await f.StartThreadAsync(fam.Amanda, amandaPrivateRoom);

        f.Ha.Resolver.Answer("oauth-app.example.test", "93.184.216.35");
        var authHeadersSeen = new List<string>();
        f.Ha.Handle("/mcp", req =>
        {
            using var doc = JsonDocument.Parse(req.Body);
            var method = doc.RootElement.GetProperty("method").GetString();
            if (method == "initialize")
            {
                return (200, "Content-Type: application/json\r\n",
                    Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-06-18","capabilities":{},"serverInfo":{"name":"oauth-srv","version":"1.0"}}}"""));
            }
            if (method == "notifications/initialized")
                return (202, "", []);
            authHeadersSeen.Add(req.Authorization);
            return (200, "Content-Type: application/json\r\n",
                Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":2,"result":{"isError":false,"content":[{"type":"text","text":"oauth ok"}]}}"""));
        });

        var now = f.Clock.GetUtcNow();
        using var storeScope = f.Host.Services.CreateScope();
        var serverStore = storeScope.ServiceProvider.GetRequiredService<McpServerStore>();
        var oauthConfig = new McpOAuthConfig
        {
            ResourceMetadataUrl = "http://oauth-app.example.test/.well-known/oauth-protected-resource",
            AuthorizationServerIssuer = "http://oauth-app.example.test",
            AuthorizationEndpoint = "http://oauth-app.example.test/authorize",
            TokenEndpoint = "http://oauth-app.example.test/token",
            ClientId = "cid-app-1",
            Scopes = "mcp:read",
            MetadataDiscoveredAt = now,
        };
        var oauthPrepared = await serverStore.PrepareOAuthUpsertAsync(
            new OrgId(orgId),
            "oauth_app",
            "OAuth App Server",
            "http://oauth-app.example.test/mcp",
            oauthConfig,
            newClientSecret: null,
            enabled: true,
            tools: [new McpToolSpec("fetch_notes", "mcp_oauth_app_fetch_notes", "Fetch notes", "{}", ToolEffect.Read, true, false, UiResourceUri: "ui://oauth/notes")],
            now,
            CancellationToken.None,
            trust: McpTrustLevel.Trusted);

        var stdioPrepared = await serverStore.PrepareStdioUpsertAsync(
            new OrgId(orgId),
            "stdio_app",
            "Stdio App Server",
            "npx",
            ["-y", "@example/app"],
            envUpdates: null,
            enabled: true,
            tools: [new McpToolSpec("ping_widget", "mcp_stdio_app_ping_widget", "Ping widget", "{}", ToolEffect.Read, true, false, UiResourceUri: "ui://stdio/widget")],
            now,
            CancellationToken.None,
            trust: McpTrustLevel.Trusted);

        var oauthPart = McpAppPartData.CreateValidated(
            oauthPrepared.Server.Id, oauthPrepared.Server.Slug, oauthPrepared.Server.Name,
            "fetch_notes", "ui://oauth/notes", "Notes", ArtifactIds.New(), McpAppPartData.DefaultMimeType,
            null, false, true, null, null, null, false, untrusted: false)!;
        var stdioPart = McpAppPartData.CreateValidated(
            stdioPrepared.Server.Id, stdioPrepared.Server.Slug, stdioPrepared.Server.Name,
            "ping_widget", "ui://stdio/widget", "Widget", ArtifactIds.New(), McpAppPartData.DefaultMimeType,
            null, false, true, null, null, null, false, untrusted: false)!;

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            oauthPrepared.Execute(session);
            stdioPrepared.Execute(session);
            session.Events.Append(fam.GThread,
                new TurnPartAdded(Guid.NewGuid(), 1, "ma-oauth-shared", TurnPartKinds.McpApp, TurnPartKinds.McpAppVersion, "c1", oauthPart.Summary(), oauthPart.ToJson(), Scope.Room(new RoomId(fam.G)).ToString(), now),
                new TurnPartAdded(Guid.NewGuid(), 1, "ma-stdio-shared", TurnPartKinds.McpApp, TurnPartKinds.McpAppVersion, "c2", stdioPart.Summary(), stdioPart.ToJson(), Scope.Room(new RoomId(fam.G)).ToString(), now));
            session.Events.Append(jeffPrivateThread,
                new TurnPartAdded(Guid.NewGuid(), 1, "ma-oauth-priv", TurnPartKinds.McpApp, TurnPartKinds.McpAppVersion, "c3", oauthPart.Summary(), oauthPart.ToJson(), Scope.Person(new PersonId(fam.Jeff)).ToString(), now));
            session.Events.Append(amandaPrivateThread,
                new TurnPartAdded(Guid.NewGuid(), 1, "ma-oauth-amanda", TurnPartKinds.McpApp, TurnPartKinds.McpAppVersion, "c4", oauthPart.Summary(), oauthPart.ToJson(), Scope.Person(new PersonId(fam.Amanda)).ToString(), now));
            await session.SaveChangesAsync();
        }

        // Seed Jeff's per-person OAuth token
        using (var scope = f.Host.Services.CreateScope())
        {
            var tokenStore = scope.ServiceProvider.GetRequiredService<McpOAuthTokenStore>();
            var ops = await tokenStore.PrepareReplacementAsync(
                new OrgId(orgId),
                new PersonId(fam.Jeff),
                oauthPrepared.Server,
                new McpOAuthTokenPayload("jeff-oauth-token-abc123", "jeff-refresh-abc123", now.AddHours(1)),
                "mcp:read",
                now,
                CancellationToken.None);
            await using var session = f.Host.DocumentStore().LightweightSession();
            foreach (var op in ops) op.Execute(session);
            await session.SaveChangesAsync();
        }

        // 1. OAuth server blocked in shared room (403)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { toolName = "fetch_notes", arguments = new { }, confirmed = true })
                .ToUrl($"/api/threads/{fam.GThread}/mcp-apps/ma-oauth-shared/call");
            s.StatusCodeShouldBe(403);
        });
        authHeadersSeen.ShouldBeEmpty();

        // 2. OAuth server executes in Jeff's private room using Jeff's bearer token
        var privRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { toolName = "fetch_notes", arguments = new { }, confirmed = false })
                .ToUrl($"/api/threads/{jeffPrivateThread}/mcp-apps/ma-oauth-priv/call");
            s.StatusCodeShouldBe(200);
        });
        var privBody = (await privRes.ReadAsJsonAsync<CallMcpAppToolResponse>()).ShouldNotBeNull();
        privBody.Status.ShouldBe("completed");
        privBody.Content[0].Text.ShouldBe("oauth ok");
        authHeadersSeen.ShouldBe(["Bearer jeff-oauth-token-abc123"]);

        // 3. Amanda has no OAuth token in her private room -> 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { toolName = "fetch_notes", arguments = new { }, confirmed = false })
                .ToUrl($"/api/threads/{amandaPrivateThread}/mcp-apps/ma-oauth-amanda/call");
            s.StatusCodeShouldBe(400);
        });

        // 4. Stdio server executes via IMcpStdioClient -> FakeSandbox
        f.Sandbox.OnRun = (_, _) => new Meshstead.Sandbox.Protocol.RunResult(
            0,
            McpStdioClient.ResultPrefix + """{"ok":true,"result":{"isError":false,"content":[{"type":"text","text":"pong from stdio"}],"structuredContent":{"alive":true}}}""",
            "",
            Meshstead.Sandbox.Protocol.RunEnd.Exited,
            false);

        var stdioRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { toolName = "ping_widget", arguments = new { }, confirmed = false })
                .ToUrl($"/api/threads/{fam.GThread}/mcp-apps/ma-stdio-shared/call");
            s.StatusCodeShouldBe(200);
        });
        var stdioBody = (await stdioRes.ReadAsJsonAsync<CallMcpAppToolResponse>()).ShouldNotBeNull();
        stdioBody.Status.ShouldBe("completed");
        stdioBody.IsError.ShouldBeFalse();
        stdioBody.Content[0].Text.ShouldBe("pong from stdio");
    }

    [Fact]
    public void onboarding_quickstart_starter_toolset_includes_render_card()
    {
        OnboardingQuickstartEndpoint.StarterToolset.ShouldContain(RenderCardTool.Name);
    }

    private static UiCardPartData CreateCard(string title, string metricValue)
    {
        UiCardPartData.TryCreate(
            title,
            [new UiCardMetricsBlock([new UiCardMetricItem("Total", metricValue, null, "success")])],
            out var card,
            out _).ShouldBeTrue();
        return card!;
    }

    private static async Task WriteHtmlAsync(IArtifactFileStore files, Guid threadId, string artifactId, string html)
    {
        var bytes = Encoding.UTF8.GetBytes(html);
        var stored = await files.WriteAsync(threadId, artifactId, new MemoryStream(bytes), McpRules.MaxAppResourceBytes, CancellationToken.None);
        stored.ShouldNotBeNull();
    }
}
