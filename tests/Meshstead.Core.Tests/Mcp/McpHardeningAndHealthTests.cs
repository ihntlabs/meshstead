using System.Text.Json;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Core.Tests.Mcp;

public class McpHardeningAndHealthTests
{
    [Fact]
    public async Task untrusted_server_requires_single_call_approval_even_for_read_tools()
    {
        var server = new McpServer
        {
            Id = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            Slug = "ext_read",
            Name = "External Reader",
            Transport = McpTransportKind.Http,
            Url = "https://mcp.example.com/mcp",
            Enabled = true,
            Trust = McpTrustLevel.Untrusted,
        };
        var readSpec = new McpToolSpec("fetch_doc", "mcp_ext_read_fetch_doc", "Reads doc", "{}", ToolEffect.Read, ReadOnlyHint: true, DestructiveHint: false);
        var writeSpec = new McpToolSpec("save_doc", "mcp_ext_read_save_doc", "Writes doc", "{}", ToolEffect.Write, ReadOnlyHint: false, DestructiveHint: false);

        // Runtime ToolDefinition escalates to Destructive while preserving spec hint
        McpRules.ToToolDefinition(server, readSpec).Effect.ShouldBe(ToolEffect.Destructive);
        readSpec.Effect.ShouldBe(ToolEffect.Read);

        var ctx = new TurnContext(
            new OrgId(server.OrgId),
            new RoomId(Guid.NewGuid()),
            new ThreadId(Guid.NewGuid()),
            new PersonId(Guid.NewGuid()),
            new HashSet<PersonId>(),
            new AgentId("bill"),
            null,
            [],
            new TurnId(Guid.NewGuid()));
        var services = new ServiceCollection().BuildServiceProvider();

        var readNeed = await new McpDynamicTool(server, readSpec)
            .ApprovalNeededAsync(new ToolCall("c1", readSpec.ToolName, """{"id":"1"}"""), ctx, services, CancellationToken.None);
        readNeed.ShouldNotBeNull();
        readNeed.Failure.ShouldBeNull();
        readNeed.Reason.ShouldContain("Untrusted MCP server");
        readNeed.TurnKey.ShouldBeNull();
        readNeed.StandingKey.ShouldBeNull();

        var writeNeed = await new McpDynamicTool(server, writeSpec)
            .ApprovalNeededAsync(new ToolCall("c2", writeSpec.ToolName, """{"id":"1"}"""), ctx, services, CancellationToken.None);
        writeNeed.ShouldNotBeNull();
        writeNeed.TurnKey.ShouldBeNull();
        writeNeed.StandingKey.ShouldBeNull();
    }

    [Fact]
    public async Task disabled_tool_on_enabled_server_is_blocked_at_approval_and_invoke()
    {
        var server = new McpServer
        {
            Id = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            Slug = "demo",
            Name = "Demo",
            Transport = McpTransportKind.Http,
            Url = "https://mcp.example.com/mcp",
            Enabled = true,
            DisabledTools = ["danger_op"],
        };
        var spec = new McpToolSpec("danger_op", "mcp_demo_danger_op", "Danger", "{}", ToolEffect.Read, true, false);
        server.Tools.Add(spec);

        server.IsToolEnabled("danger_op").ShouldBeFalse();
        server.EnabledTools().ShouldBeEmpty();

        var ctx = new TurnContext(
            new OrgId(server.OrgId),
            new RoomId(Guid.NewGuid()),
            new ThreadId(Guid.NewGuid()),
            new PersonId(Guid.NewGuid()),
            new HashSet<PersonId>(),
            new AgentId("bill"),
            null,
            [],
            new TurnId(Guid.NewGuid()));
        var services = new ServiceCollection().BuildServiceProvider();
        var tool = new McpDynamicTool(server, spec);

        var need = await tool.ApprovalNeededAsync(new ToolCall("c1", spec.ToolName, "{}"), ctx, services, CancellationToken.None);
        need.ShouldNotBeNull();
        need.Failure.ShouldNotBeNull().ShouldContain("currently disabled");

        var result = await tool.InvokeAsync(new ToolCall("c1", spec.ToolName, "{}"), ctx, services, CancellationToken.None);
        result.Outcome.ShouldBe(ToolOutcome.Failed);
        result.Content.ShouldContain("currently disabled");
    }

    [Fact]
    public void json_rpc_sanitizes_tool_descriptions_and_extracted_content()
    {
        var tagPayload = char.ConvertFromUtf32(0xE0041) + char.ConvertFromUtf32(0xE0042);
        using var toolDoc = JsonDocument.Parse($$"""
            {
              "name": "read_item",
              "description": "Reads\u200B item{{tagPayload}}!",
              "inputSchema": { "type": "object", "properties": {} }
            }
            """);
        var spec = McpJsonRpc.TryParseToolSpec("demo", toolDoc.RootElement, new HashSet<string>(StringComparer.Ordinal));
        spec.ShouldNotBeNull();
        spec.Description.ShouldBe("Reads item!");

        using var resultDoc = JsonDocument.Parse($$"""
            {
              "content": [
                { "type": "text", "text": "Output\u202E{{tagPayload}} ok" },
                { "type": "resource", "resource": { "text": "Res\uFEFF text" } }
              ]
            }
            """);
        var (text, _) = McpJsonRpc.ExtractContent(resultDoc.RootElement);
        text.ShouldBe("Output ok\nRes text");
    }

    [Fact]
    public void health_tracker_applies_exponential_backoff_and_resets_server_cleanly()
    {
        var time = new ManualTime();
        var options = new McpStdioOptions
        {
            CircuitBreakerFailureThreshold = 2,
            CircuitBreakerFailureWindow = TimeSpan.FromMinutes(2),
            CircuitBreakerOpenDuration = TimeSpan.FromSeconds(5),
            CircuitBreakerMaxOpenDuration = TimeSpan.FromSeconds(25),
        };
        var tracker = new McpHealthTracker(options, time);
        var org = new OrgId(Guid.NewGuid());
        const string slug = "flaky";
        const string key = "stdio:flaky";

        // 1 failure -> Degraded
        tracker.RecordFailure(key, org, slug, "boom 1");
        tracker.GetServerHealth(org, slug).Status.ShouldBe(McpHealthStatus.Degraded);
        tracker.GetServerHealth(org, slug).RecentFailures.ShouldBe(1);

        // 2nd failure -> Open for 5s (trip 1)
        tracker.RecordFailure(key, org, slug, "boom 2");
        var h1 = tracker.GetServerHealth(org, slug);
        h1.Status.ShouldBe(McpHealthStatus.Open);
        h1.ConsecutiveTrips.ShouldBe(1);
        tracker.TryEnter(key, org, slug, out _).ShouldBeFalse();

        // Advance 5s -> HalfOpen probe allowed, fails -> Open for 10s (trip 2)
        time.Advance(TimeSpan.FromSeconds(5));
        tracker.GetServerHealth(org, slug).Status.ShouldBe(McpHealthStatus.HalfOpen);
        tracker.TryEnter(key, org, slug, out _).ShouldBeTrue();
        tracker.RecordFailure(key, org, slug, "boom 3");
        tracker.TryEnter(key, org, slug, out _).ShouldBeFalse();

        time.Advance(TimeSpan.FromSeconds(9));
        tracker.TryEnter(key, org, slug, out _).ShouldBeFalse();
        time.Advance(TimeSpan.FromSeconds(1));
        tracker.TryEnter(key, org, slug, out _).ShouldBeTrue();
        tracker.RecordFailure(key, org, slug, "boom 4"); // trip 3 -> 20s

        time.Advance(TimeSpan.FromSeconds(20));
        tracker.TryEnter(key, org, slug, out _).ShouldBeTrue();
        tracker.RecordFailure(key, org, slug, "boom 5"); // trip 4 -> 40s clamped to 25s max
        var hMax = tracker.GetServerHealth(org, slug);
        hMax.NextRetryAt.ShouldBe(time.GetUtcNow() + TimeSpan.FromSeconds(25));

        // ResetServer clears both standard and @wsKey sessions
        tracker.RecordFailure($"{key}@p-123", org, slug, "boom ws");
        tracker.ResetServer(org, slug);
        tracker.GetServerHealth(org, slug).Status.ShouldBe(McpHealthStatus.Healthy);
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
