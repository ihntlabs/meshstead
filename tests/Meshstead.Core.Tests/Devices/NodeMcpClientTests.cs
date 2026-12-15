using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Meshstead.Node;
using Meshstead.NodeProtocol;

namespace Meshstead.Core.Tests.Devices;

public sealed class NodeMcpClientTests
{
    [Fact]
    public async Task stdio_transport_initializes_paginates_tools_list_and_calls_tool()
    {
        var transport = new FakeMcpTransport(req =>
        {
            using var doc = JsonDocument.Parse(req);
            var id = doc.RootElement.GetProperty("id").GetInt32();
            var method = doc.RootElement.GetProperty("method").GetString();

            return method switch
            {
                "initialize" => new McpJsonRpcResponse("2.0", id, JsonDocument.Parse("""{"protocolVersion":"2024-11-05"}""").RootElement),
                "tools/list" => HandlePaginatedList(id, doc.RootElement),
                "tools/call" => HandleToolCall(id, doc.RootElement),
                _ => throw new InvalidOperationException($"Unexpected method {method}"),
            };
        });

        await using var client = new NodeMcpClient("blender", transport, knownSecrets: ["msn_supersecret_token_12345678901234567890", "blender-secret-key-9999"]);
        var tools = await client.InitializeAndListToolsAsync(CancellationToken.None);

        tools.Count.ShouldBe(2);
        tools[0].RemoteName.ShouldBe("get_scene_info");
        tools[0].ReadOnlyHint.ShouldBe(true);
        tools[0].DestructiveHint.ShouldBe(false);
        tools[1].RemoteName.ShouldBe("delete_object");
        tools[1].DestructiveHint.ShouldBe(true);
        transport.Notifications.Count.ShouldBe(1);

        var args = JsonDocument.Parse("""{"name":"Cube"}""").RootElement;
        var res = await client.CallToolAsync("get_scene_info", args, CancellationToken.None);
        res.Ok.ShouldBeTrue();
        res.Text.ShouldContain("Cube");
        res.Text.ShouldNotContain("blender-secret-key-9999");
        res.Text.ShouldContain(NodeSecretScrubber.Removed);
    }

    [Fact]
    public async Task http_transport_handles_json_and_sse_with_session_and_auth_headers()
    {
        var seenHeaders = new List<(string? SessionId, string? ProtocolVersion, string? Auth)>();
        var handler = new FakeHttpMessageHandler(async (req, _) =>
        {
            var sid = req.Headers.TryGetValues("Mcp-Session-Id", out var s) ? s.FirstOrDefault() : null;
            var pv = req.Headers.TryGetValues("MCP-Protocol-Version", out var p) ? p.FirstOrDefault() : null;
            var auth = req.Headers.Authorization?.ToString();
            seenHeaders.Add((sid, pv, auth));

            var body = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var method = doc.RootElement.GetProperty("method").GetString();

            if (method == "notifications/initialized")
                return new HttpResponseMessage(HttpStatusCode.Accepted);

            var id = doc.RootElement.GetProperty("id").GetInt32();
            if (method == "initialize")
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$$"""{"jsonrpc":"2.0","id":{{{id}}},"result":{"protocolVersion":"2025-03-26"}}""", Encoding.UTF8, "application/json"),
                };
                resp.Headers.TryAddWithoutValidation("Mcp-Session-Id", "sess-abc-123");
                return resp;
            }

            if (method == "tools/list")
            {
                var sse = $"event: message\ndata: {{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"tools\":[{{\"name\":\"render_view\",\"description\":\"Render\"}}]}}}}\n\n";
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                };
                return resp;
            }

            if (method == "tools/call")
            {
                var sse = $"data: {{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"content\":[{{\"type\":\"text\",\"text\":\"ok-sse\"}}]}}}}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                };
            }

            throw new InvalidOperationException($"Unexpected method {method}");
        });

        using var invoker = new HttpMessageInvoker(handler);
        await using var transport = new HttpNodeMcpTransport(
            "http://127.0.0.1:8765/mcp",
            allowLan: false,
            authHeaderName: "Authorization",
            authToken: "my-local-token",
            httpClient: invoker);
        await using var client = new NodeMcpClient("unity", transport);

        var tools = await client.InitializeAndListToolsAsync(CancellationToken.None);
        tools.Count.ShouldBe(1);
        tools[0].RemoteName.ShouldBe("render_view");

        var callRes = await client.CallToolAsync("render_view", JsonDocument.Parse("{}").RootElement, CancellationToken.None);
        callRes.Ok.ShouldBeTrue();
        callRes.Text.ShouldBe("ok-sse");

        seenHeaders.Count.ShouldBe(4);
        seenHeaders[0].SessionId.ShouldBeNull();
        seenHeaders[1].SessionId.ShouldBe("sess-abc-123");
        seenHeaders[2].SessionId.ShouldBe("sess-abc-123");
        seenHeaders[2].ProtocolVersion.ShouldBe(HttpNodeMcpTransport.StreamableHttpProtocolVersion);
        seenHeaders[2].Auth.ShouldBe("Bearer my-local-token");
    }

    [Theory]
    [InlineData("image/png", new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 })]
    [InlineData("image/jpeg", new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 })]
    [InlineData("image/webp", new byte[] { 0x52, 0x49, 0x46, 0x46, 0x10, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50 })]
    public async Task call_tool_accepts_valid_png_jpeg_and_webp_images(string mimeType, byte[] rawBytes)
    {
        var b64 = Convert.ToBase64String(rawBytes);
        var transport = CreateSingleCallTransport($$"""{"content":[{"type":"image","data":"{{b64}}","mimeType":"{{mimeType}}"}]}""");
        await using var client = new NodeMcpClient("blender", transport);

        var res = await client.CallToolAsync("snap", JsonDocument.Parse("{}").RootElement, CancellationToken.None);
        res.Ok.ShouldBeTrue();
        res.ImageBytes.ShouldBe(rawBytes);
        res.ImageMediaType.ShouldBe(mimeType);
    }

    [Fact]
    public async Task call_tool_rejects_spoofed_image_magic_bytes()
    {
        var spoofed = Convert.ToBase64String(Encoding.UTF8.GetBytes("not-a-real-image-payload"));
        var transport = CreateSingleCallTransport($$"""{"content":[{"type":"image","data":"{{spoofed}}","mimeType":"image/png"}]}""");
        await using var client = new NodeMcpClient("blender", transport);

        var res = await client.CallToolAsync("snap", JsonDocument.Parse("{}").RootElement, CancellationToken.None);
        res.Ok.ShouldBeFalse();
        res.ErrorCode.ShouldBe(NodeToolErrorCode.BinaryFile);
    }

    [Fact]
    public async Task call_tool_times_out_and_resets_transport()
    {
        var transport = new FakeMcpTransport(async (req, ct) =>
        {
            using var doc = JsonDocument.Parse(req);
            var id = doc.RootElement.GetProperty("id").GetInt32();
            var method = doc.RootElement.GetProperty("method").GetString();
            if (method == "initialize")
                return new McpJsonRpcResponse("2.0", id, JsonDocument.Parse("{}").RootElement);
            if (method == "tools/list")
                return new McpJsonRpcResponse("2.0", id, JsonDocument.Parse("""{"tools":[{"name":"slow"}]}""").RootElement);

            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new McpJsonRpcResponse("2.0", id, JsonDocument.Parse("{}").RootElement);
        });

        await using var client = new NodeMcpClient("blender", transport, callTimeout: TimeSpan.FromMilliseconds(50));
        var res = await client.CallToolAsync("slow", JsonDocument.Parse("{}").RootElement, CancellationToken.None);

        res.Ok.ShouldBeFalse();
        res.ErrorCode.ShouldBe(NodeToolErrorCode.TimedOut);
        transport.ResetCount.ShouldBeGreaterThan(0);
    }

    [Fact]
    public void lease_manager_tracks_per_slug_expiry_and_revocation()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var leases = new NodeMcpLeaseManager(clock);

        leases.TryGetActive("blender", out _).ShouldBeFalse();

        // Clamps above MaxCuaLeaseMinutes (15m)
        var exp = leases.Grant("blender", TimeSpan.FromMinutes(30));
        exp.ShouldBe(clock.GetUtcNow() + TimeSpan.FromMinutes(15));
        leases.Grant("godot", TimeSpan.FromMinutes(5));

        leases.TryGetActive("blender", out _).ShouldBeTrue();
        leases.GetActiveExpiries().Count.ShouldBe(2);

        clock.Advance(TimeSpan.FromMinutes(6));
        leases.TryGetActive("godot", out _).ShouldBeFalse();
        leases.TryGetActive("blender", out _).ShouldBeTrue();
        leases.GetActiveExpiries().Count.ShouldBe(1);

        leases.Revoke("blender", "user-stopped").ShouldBeTrue();
        leases.GetLastRevokeReason("blender").ShouldBe("user-stopped");
        leases.TryGetActive("blender", out _).ShouldBeFalse();

        leases.Grant("blender", TimeSpan.FromMinutes(2));
        leases.RevokeAll("node-disconnected").ShouldBe(1);
        leases.GetActiveExpiries().ShouldBeEmpty();
    }

    private static FakeMcpTransport CreateSingleCallTransport(string resultJson) =>
        new(req =>
        {
            using var doc = JsonDocument.Parse(req);
            var id = doc.RootElement.GetProperty("id").GetInt32();
            var method = doc.RootElement.GetProperty("method").GetString();
            return method switch
            {
                "initialize" => new McpJsonRpcResponse("2.0", id, JsonDocument.Parse("{}").RootElement),
                "tools/list" => new McpJsonRpcResponse("2.0", id, JsonDocument.Parse("""{"tools":[{"name":"snap"}]}""").RootElement),
                "tools/call" => new McpJsonRpcResponse("2.0", id, JsonDocument.Parse(resultJson).RootElement),
                _ => throw new InvalidOperationException($"Unexpected method {method}"),
            };
        });

    private static McpJsonRpcResponse HandlePaginatedList(int id, JsonElement root)
    {
        string? cursor = null;
        if (root.TryGetProperty("params", out var p) && p.TryGetProperty("cursor", out var c))
            cursor = c.GetString();

        var json = cursor is null
            ? """{"tools":[{"name":"get_scene_info","description":"Inspect scene","annotations":{"readOnlyHint":true,"destructiveHint":false}}],"nextCursor":"page-2"}"""
            : """{"tools":[{"name":"delete_object","description":"Delete object","annotations":{"readOnlyHint":false,"destructiveHint":true}}]}""";

        return new McpJsonRpcResponse("2.0", id, JsonDocument.Parse(json).RootElement);
    }

    private static McpJsonRpcResponse HandleToolCall(int id, JsonElement root)
    {
        var name = root.GetProperty("params").GetProperty("arguments").GetProperty("name").GetString();
        var json = $$"""{"content":[{"type":"text","text":"Selected {{name}} with key blender-secret-key-9999"}]}""";
        return new McpJsonRpcResponse("2.0", id, JsonDocument.Parse(json).RootElement);
    }

    private sealed class FakeMcpTransport : INodeMcpTransport
    {
        private readonly Func<string, CancellationToken, Task<McpJsonRpcResponse>> _handler;

        public FakeMcpTransport(Func<string, McpJsonRpcResponse> syncHandler)
            : this((req, _) => Task.FromResult(syncHandler(req))) { }

        public FakeMcpTransport(Func<string, CancellationToken, Task<McpJsonRpcResponse>> handler) =>
            _handler = handler;

        public bool IsConnected { get; private set; }
        public int ResetCount { get; private set; }
        public List<string> Notifications { get; } = [];

        public Task EnsureConnectedAsync(CancellationToken ct)
        {
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task<McpJsonRpcResponse> SendRequestAsync(string requestJson, int expectedId, CancellationToken ct) =>
            _handler(requestJson, ct);

        public Task SendNotificationAsync(string notificationJson, CancellationToken ct)
        {
            Notifications.Add(notificationJson);
            return Task.CompletedTask;
        }

        public void Reset()
        {
            IsConnected = false;
            ResetCount++;
        }

        public ValueTask DisposeAsync()
        {
            Reset();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class FakeHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
