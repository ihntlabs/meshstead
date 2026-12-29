using System.Text.Json;
using Meshstead.Orgs;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Meshstead.Web.Tests.Mcp;

[Collection("meshstead")]
public class AdminMcpHardeningTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task untrusted_trust_live_tool_toggles_sync_preservation_and_reconnect_work_end_to_end()
    {
        var fam = await f.FamilyAsync();

        f.Sandbox.OnRun = (_, req) =>
        {
            using var payload = JsonDocument.Parse(req.Stdin!);
            var op = payload.RootElement.GetProperty("op").GetString();
            if (op == "discover")
            {
                return new Meshstead.Sandbox.Protocol.RunResult(0,
                    McpStdioClient.ResultPrefix + """{"ok":true,"tools":[{"name":"read_alpha","description":"Alpha\u200B","inputSchema":{"type":"object","properties":{}},"annotations":{"readOnlyHint":true}},{"name":"write_beta","description":"Beta","inputSchema":{"type":"object","properties":{}},"annotations":{"readOnlyHint":false}}]}""",
                    "", Meshstead.Sandbox.Protocol.RunEnd.Exited, false);
            }
            return new Meshstead.Sandbox.Protocol.RunResult(0,
                McpStdioClient.ResultPrefix + """{"ok":true,"result":{"isError":false,"content":[{"type":"text","text":"ok"}]}}""",
                "", Meshstead.Sandbox.Protocol.RunEnd.Exited, false);
        };

        // 1. Create untrusted stdio MCP server
        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                name = "Hardened Stdio",
                transport = "stdio",
                command = "npx",
                args = new[] { "-y", "@example/hardened" },
                trust = "untrusted",
            }).ToUrl("/api/admin/mcp/hardened_stdio");
            s.StatusCodeShouldBe(200);
        });
        using (var doc = JsonDocument.Parse(createRes.ReadAsText()))
        {
            doc.RootElement.GetProperty("trust").GetString().ShouldBe("untrusted");
            doc.RootElement.GetProperty("health").GetProperty("status").GetString().ShouldBe("healthy");
            var tools = doc.RootElement.GetProperty("tools");
            tools.GetArrayLength().ShouldBe(2);
            tools[0].GetProperty("enabled").GetBoolean().ShouldBeTrue();
            tools[0].GetProperty("description").GetString().ShouldBe("Alpha");
        }

        // 2. Disable read_alpha live -> excluded from /api/admin/tools, unknown tool returns 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { remoteName = "missing_tool", enabled = false })
                .ToUrl("/api/admin/mcp/hardened_stdio/tools/enabled");
            s.StatusCodeShouldBe(400);
        });

        var toggleRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { remoteName = "read_alpha", enabled = false })
                .ToUrl("/api/admin/mcp/hardened_stdio/tools/enabled");
            s.StatusCodeShouldBe(200);
        });
        using (var doc = JsonDocument.Parse(toggleRes.ReadAsText()))
        {
            var tools = doc.RootElement.GetProperty("tools").EnumerateArray().ToDictionary(
                t => t.GetProperty("remoteName").GetString()!,
                t => t.GetProperty("enabled").GetBoolean());
            tools["read_alpha"].ShouldBeFalse();
            tools["write_beta"].ShouldBeTrue();
        }

        var adminToolsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/tools");
            s.StatusCodeShouldBe(200);
        });
        adminToolsRes.ReadAsText().ShouldNotContain("mcp_hardened_stdio_read_alpha");
        adminToolsRes.ReadAsText().ShouldContain("mcp_hardened_stdio_write_beta");

        // 3. Re-sync preserves DisabledTools!
        var syncRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url("/api/admin/mcp/hardened_stdio/sync");
            s.StatusCodeShouldBe(200);
        });
        using (var doc = JsonDocument.Parse(syncRes.ReadAsText()))
        {
            var tools = doc.RootElement.GetProperty("tools").EnumerateArray().ToDictionary(
                t => t.GetProperty("remoteName").GetString()!,
                t => t.GetProperty("enabled").GetBoolean());
            tools["read_alpha"].ShouldBeFalse();
            tools["write_beta"].ShouldBeTrue();
        }

        // 4. Enable all restores both
        var enableAllRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = true, all = true })
                .ToUrl("/api/admin/mcp/hardened_stdio/tools/enabled");
            s.StatusCodeShouldBe(200);
        });
        using (var doc = JsonDocument.Parse(enableAllRes.ReadAsText()))
        {
            doc.RootElement.GetProperty("tools").EnumerateArray()
                .ShouldAllBe(t => t.GetProperty("enabled").GetBoolean());
        }

        // 5. Reconnect resets circuit breaker health back to healthy
        var health = f.Host.Services.GetRequiredService<IMcpHealthTracker>();
        Guid orgId;
        await using (var q = f.Query())
            orgId = (await q.LoadAsync<Meshstead.Rooms.ConversationThread>(fam.PJThread))!.OrgId;
        var org = new OrgId(orgId);
        for (var i = 0; i < 3; i++)
            health.RecordFailure("stdio:hardened_stdio", org, "hardened_stdio", "simulated crash");
        health.GetServerHealth(org, "hardened_stdio").Status.ShouldBe(McpHealthStatus.Open);

        var reconnectRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url("/api/admin/mcp/hardened_stdio/reconnect");
            s.StatusCodeShouldBe(200);
        });
        using (var doc = JsonDocument.Parse(reconnectRes.ReadAsText()))
        {
            doc.RootElement.GetProperty("health").GetProperty("status").GetString().ShouldBe("healthy");
        }
    }

    [Fact]
    public void mcp_server_view_reports_downgraded_from_destructive_accurately()
    {
        var sendInvoice = new Meshstead.Mcp.McpToolSpec("send_invoice", "mcp_bill_send_invoice", "Send", "{}", Meshstead.Tools.ToolEffect.Destructive, ReadOnlyHint: false, DestructiveHint: true);
        var deleteInvoice = new Meshstead.Mcp.McpToolSpec("delete_invoice", "mcp_bill_delete_invoice", "Delete", "{}", Meshstead.Tools.ToolEffect.Destructive, ReadOnlyHint: false, DestructiveHint: true);
        var updateInvoice = new Meshstead.Mcp.McpToolSpec("update_invoice", "mcp_bill_update_invoice", "Update", "{}", Meshstead.Tools.ToolEffect.Destructive, ReadOnlyHint: false, DestructiveHint: true);

        var trusted = new Meshstead.Mcp.McpServer
        {
            Id = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            Slug = "bill",
            Name = "Billing",
            Trust = Meshstead.Mcp.McpTrustLevel.Trusted,
            Tools = [sendInvoice, deleteInvoice, updateInvoice],
            ToolEffectOverrides = new Dictionary<string, Meshstead.Tools.ToolEffect>
            {
                ["update_invoice"] = Meshstead.Tools.ToolEffect.Destructive,
            },
        };

        var trustedView = Meshstead.Web.Admin.McpServerView.Of(trusted);
        trustedView.Tools.Single(t => t.RemoteName == "send_invoice").DowngradedFromDestructive.ShouldBeTrue();
        trustedView.Tools.Single(t => t.RemoteName == "send_invoice").Effect.ShouldBe(Meshstead.Tools.ToolEffect.Write);
        trustedView.Tools.Single(t => t.RemoteName == "delete_invoice").DowngradedFromDestructive.ShouldBeFalse();
        trustedView.Tools.Single(t => t.RemoteName == "update_invoice").DowngradedFromDestructive.ShouldBeFalse();

        var untrusted = new Meshstead.Mcp.McpServer
        {
            Id = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            Slug = "bill",
            Name = "Billing",
            Trust = Meshstead.Mcp.McpTrustLevel.Untrusted,
            Tools = [sendInvoice],
        };
        Meshstead.Web.Admin.McpServerView.Of(untrusted).Tools.Single().DowngradedFromDestructive.ShouldBeFalse();
    }
}
