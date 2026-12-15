using System.Text.Json;
using Meshstead.Node;
using Meshstead.NodeProtocol;

namespace Meshstead.Core.Tests.Devices;

public sealed class NodeMcpRunnerTests
{
    private static readonly byte[] ValidPngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00];
    private static readonly byte[] ValidJpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
    private static readonly byte[] ValidWebpBytes = [0x52, 0x49, 0x46, 0x46, 0x24, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50];

    [Fact]
    public async Task manager_discovers_filters_tools_and_handles_unhealthy_server()
    {
        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            LocalMcpServers =
            [
                new LocalMcpServerConfig
                {
                    Slug = "blender",
                    Name = "Blender",
                    Command = "uvx",
                    Args = ["blender-mcp"],
                    Posture = NodeLocalMcpPosture.Lease,
                    DisabledTools = ["dangerous_op"],
                },
                new LocalMcpServerConfig
                {
                    Slug = "broken",
                    Name = "Broken",
                    Command = "missing-cmd",
                    Posture = NodeLocalMcpPosture.Ask,
                },
            ],
        });

        await using var manager = new NodeMcpManager(
            new NodePolicyHolder(policy),
            clientFactory: cfg =>
            {
                if (cfg.Slug == "broken")
                    throw new InvalidOperationException("spawn failed with msn_secret_token_value_1234567890123456");

                return new NodeMcpClient(cfg.Slug, new StubMcpTransport(req =>
                {
                    using var doc = JsonDocument.Parse(req);
                    var id = doc.RootElement.GetProperty("id").GetInt32();
                    var method = doc.RootElement.GetProperty("method").GetString();
                    return method switch
                    {
                        "initialize" => new McpJsonRpcResponse("2.0", id, JsonDocument.Parse("""{"protocolVersion":"2024-11-05"}""").RootElement),
                        "tools/list" => new McpJsonRpcResponse("2.0", id, JsonDocument.Parse("""{"tools":[{"name":"get_scene_info","description":"Scene"},{"name":"dangerous_op","description":"Danger"}]}""").RootElement),
                        _ => new McpJsonRpcResponse("2.0", id, JsonDocument.Parse("""{"content":[]}""").RootElement),
                    };
                }));
            },
            ownToken: "msn_secret_token_value_1234567890123456");

        await manager.DiscoverAllAsync();

        var advertised = manager.GetAdvertisedServers();
        advertised.Count.ShouldBe(2);

        var blender = advertised.Single(s => s.Slug == "blender");
        blender.Healthy.ShouldBeTrue();
        blender.Tools!.Select(t => t.RemoteName).ShouldBe(["get_scene_info"]);

        var broken = advertised.Single(s => s.Slug == "broken");
        broken.Healthy.ShouldBeFalse();
        broken.Error.ShouldNotBeNull();
        broken.Error.ShouldNotContain("msn_secret_token_value_1234567890123456");

        manager.TryResolveTool("device_mcp_blender_get_scene_info", out _, out _, out var resolvedTool).ShouldBeTrue();
        resolvedTool!.RemoteName.ShouldBe("get_scene_info");
        manager.TryResolveTool("device_mcp_blender_dangerous_op", out _, out _, out _).ShouldBeFalse();
    }

    [Fact]
    public async Task runner_enforces_postures_leases_device_stripping_scrubbing_and_image_validation()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var lastArgsSeen = "";
        byte[]? nextImage = null;
        string? nextMime = null;
        var nextText = "ok";

        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            LocalMcpServers =
            [
                new LocalMcpServerConfig
                {
                    Slug = "blender",
                    Name = "Blender",
                    Command = "uvx",
                    Posture = NodeLocalMcpPosture.Lease,
                    LeaseMinutes = 10,
                },
                new LocalMcpServerConfig
                {
                    Slug = "godot",
                    Name = "Godot",
                    Command = "npx",
                    Posture = NodeLocalMcpPosture.Off,
                },
            ],
        });

        await using var manager = new NodeMcpManager(
            new NodePolicyHolder(policy),
            clientFactory: cfg => new NodeMcpClient(cfg.Slug, new StubMcpTransport(req =>
            {
                using var doc = JsonDocument.Parse(req);
                var id = doc.RootElement.GetProperty("id").GetInt32();
                var method = doc.RootElement.GetProperty("method").GetString();
                if (method == "initialize")
                    return new McpJsonRpcResponse("2.0", id, JsonDocument.Parse("""{"protocolVersion":"2024-11-05"}""").RootElement);
                if (method == "tools/list")
                    return new McpJsonRpcResponse("2.0", id, JsonDocument.Parse("""{"tools":[{"name":"render","description":"Render"}]}""").RootElement);

                lastArgsSeen = doc.RootElement.GetProperty("params").GetProperty("arguments").GetRawText();
                if (nextImage is not null)
                {
                    var b64 = Convert.ToBase64String(nextImage);
                    var json = $$"""{"content":[{"type":"text","text":"{{nextText}}"},{"type":"image","data":"{{b64}}","mimeType":"{{nextMime}}"}]}""";
                    return new McpJsonRpcResponse("2.0", id, JsonDocument.Parse(json).RootElement);
                }
                return new McpJsonRpcResponse("2.0", id, JsonDocument.Parse($$"""{"content":[{"type":"text","text":"{{nextText}}"}]}""").RootElement);
            }), clock: clock, knownSecrets: ["msn_live_token_12345678901234567890"]),
            clock: clock,
            ownToken: "msn_live_token_12345678901234567890");

        await manager.DiscoverAllAsync();

        var approvals = new StubApprovalBroker(NodeApprovalDecision.AllowOnce);
        var leaseManager = new NodeMcpLeaseManager(clock);
        var runner = new NodeMcpRunner(
            approvals,
            leaseManager,
            manager,
            ownToken: "msn_live_token_12345678901234567890",
            clock: clock);

        // 1. Off posture refuses without prompting.
        var offResp = await runner.ExecuteAsync(new NodeToolRequest("c1", "device_mcp_godot_render", "{}", "jules", 30), null, CancellationToken.None);
        offResp.Ok.ShouldBeFalse();
        offResp.ErrorCode.ShouldBe(NodeToolErrorCode.PolicyOff);
        approvals.PromptCount.ShouldBe(0);

        // 2. Lease posture prompts once, strips "device" arg, scrubs token, returns JPEG image.
        nextImage = ValidJpegBytes;
        nextMime = "image/jpeg";
        nextText = "rendered msn_live_token_12345678901234567890";
        var firstResp = await runner.ExecuteAsync(
            new NodeToolRequest("c2", "device_mcp_blender_render", """{"device":"laptop","samples":32}""", "jules", 30),
            null,
            CancellationToken.None);
        firstResp.Ok.ShouldBeTrue();
        firstResp.HasBinary.ShouldBeTrue();
        firstResp.BinaryMediaType.ShouldBe("image/jpeg");
        firstResp.BinaryData.ShouldBe(ValidJpegBytes);
        firstResp.Content.ShouldNotContain("msn_live_token_12345678901234567890");
        lastArgsSeen.ShouldNotContain("\"device\"");
        lastArgsSeen.ShouldContain("\"samples\":32");
        approvals.PromptCount.ShouldBe(1);

        // 3. Second call within lease skips prompt and returns WebP.
        nextImage = ValidWebpBytes;
        nextMime = "image/webp";
        nextText = "webp ok";
        var secondResp = await runner.ExecuteAsync(
            new NodeToolRequest("c3", "device_mcp_blender_render", "{}", "jules", 30),
            null,
            CancellationToken.None);
        secondResp.Ok.ShouldBeTrue();
        secondResp.BinaryMediaType.ShouldBe("image/webp");
        approvals.PromptCount.ShouldBe(1);

        // 4. Revoking lease forces prompt on next call (and Deny blocks execution).
        leaseManager.Revoke("blender", "user revoked").ShouldBeTrue();
        approvals.NextDecision = NodeApprovalDecision.Deny;
        var deniedResp = await runner.ExecuteAsync(
            new NodeToolRequest("c4", "device_mcp_blender_render", "{}", "jules", 30),
            null,
            CancellationToken.None);
        deniedResp.Ok.ShouldBeFalse();
        deniedResp.ErrorCode.ShouldBe(NodeToolErrorCode.ApprovalDenied);
        approvals.PromptCount.ShouldBe(2);

        // 5. PNG works too when approved.
        approvals.NextDecision = NodeApprovalDecision.AllowOnce;
        nextImage = ValidPngBytes;
        nextMime = "image/png";
        var pngResp = await runner.ExecuteAsync(
            new NodeToolRequest("c5", "device_mcp_blender_render", "{}", "jules", 30),
            null,
            CancellationToken.None);
        pngResp.Ok.ShouldBeTrue();
        pngResp.BinaryMediaType.ShouldBe("image/png");
    }

    private sealed class StubApprovalBroker(NodeApprovalDecision initialDecision) : ILocalApprovalBroker
    {
        public NodeApprovalDecision NextDecision { get; set; } = initialDecision;
        public int PromptCount { get; private set; }

        public async Task<NodeApprovalDecision> RequestApprovalAsync(
            string callKey,
            string tool,
            string summary,
            string? path,
            string? detail,
            string? agentName,
            TimeSpan timeout,
            Func<NodeApprovalPrompt, Task>? onPrompted,
            CancellationToken ct)
        {
            PromptCount++;
            if (onPrompted is not null)
            {
                await onPrompted(new NodeApprovalPrompt(
                    "appr-" + PromptCount,
                    callKey,
                    tool,
                    summary,
                    path,
                    detail,
                    agentName,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow + timeout));
            }
            return NextDecision;
        }
    }

    private sealed class StubMcpTransport(Func<string, McpJsonRpcResponse> handler) : INodeMcpTransport
    {
        public bool IsConnected { get; private set; }
        public Task EnsureConnectedAsync(CancellationToken ct) { IsConnected = true; return Task.CompletedTask; }
        public Task<McpJsonRpcResponse> SendRequestAsync(string requestJson, int expectedId, CancellationToken ct) =>
            Task.FromResult(handler(requestJson));
        public Task SendNotificationAsync(string notificationJson, CancellationToken ct) => Task.CompletedTask;
        public void Reset() => IsConnected = false;
        public ValueTask DisposeAsync() { Reset(); return ValueTask.CompletedTask; }
    }

    private sealed class FakeClock(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
