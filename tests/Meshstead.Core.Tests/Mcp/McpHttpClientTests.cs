using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Meshstead.Core.Tests.Mcp;

public class McpHttpClientTests
{
    private sealed class StubTransport(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : IConnectionTransport
    {
        public HttpMessageHandler Create(IReadOnlyList<ApprovedDestination> destinations) => new Handler(respond);

        private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                respond(request);
        }
    }

    private static HttpResponseMessage JsonResponse(string json, string? sessionId = null)
    {
        var resp = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (sessionId is not null)
            resp.Headers.Add("MCP-Session-Id", sessionId);
        return resp;
    }

    [Fact]
    public async Task discover_tools_handles_session_pagination_and_annotations()
    {
        var seenMethods = new List<string>();
        var seenSessions = new List<string?>();
        string? seenAuth = null;

        var transport = new StubTransport(async req =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            seenAuth ??= req.Headers.Authorization?.ToString();
            seenSessions.Add(req.Headers.TryGetValues("MCP-Session-Id", out var vals) ? vals.FirstOrDefault() : null);

            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var method = doc.RootElement.GetProperty("method").GetString()!;
            seenMethods.Add(method);

            if (method == "initialize")
            {
                var id = doc.RootElement.GetProperty("id").GetInt32();
                return JsonResponse($$"""{"jsonrpc":"2.0","id":{{id}},"result":{"protocolVersion":"2025-03-26","capabilities":{},"serverInfo":{"name":"Demo","version":"1.0"} } }""", sessionId: "sess-42");
            }
            if (method == "notifications/initialized")
            {
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }
            if (method == "tools/list")
            {
                var id = doc.RootElement.GetProperty("id").GetInt32();
                var hasCursor = doc.RootElement.GetProperty("params").TryGetProperty("cursor", out _);
                if (!hasCursor)
                {
                    return JsonResponse($$$"""
                    {
                      "jsonrpc": "2.0",
                      "id": {{{id}}},
                      "result": {
                        "tools": [
                          { "name": "read_page", "description": "Reads page", "inputSchema": {"type":"object","properties":{}}, "annotations": {"readOnlyHint": true} },
                          { "name": "click_el", "description": "Clicks element", "inputSchema": {"type":"object","properties":{}}, "annotations": {"readOnlyHint": false} }
                        ],
                        "nextCursor": "p2"
                      }
                    }
                    """);
                }
                return JsonResponse($$$"""
                {
                  "jsonrpc": "2.0",
                  "id": {{{id}}},
                  "result": {
                    "tools": [
                      { "name": "drop_db", "description": "Deletes everything", "inputSchema": {"type":"object","properties":{}}, "annotations": {"destructiveHint": true} }
                    ]
                  }
                }
                """);
            }
            throw new InvalidOperationException($"Unexpected method {method}");
        });

        var client = new McpHttpClient(transport);
        var result = await client.DiscoverToolsAsync(
            "pw", "Playwright", new Uri("https://mcp.example.com/mcp"),
            McpAuthKind.Bearer, null, "secret-token", [], CancellationToken.None);

        seenAuth.ShouldBe("Bearer secret-token");
        seenMethods.ShouldBe(["initialize", "notifications/initialized", "tools/list", "tools/list"]);
        seenSessions[0].ShouldBeNull();
        seenSessions[1].ShouldBe("sess-42");
        seenSessions[2].ShouldBe("sess-42");
        seenSessions[3].ShouldBe("sess-42");

        result.Tools.Count.ShouldBe(3);
        result.Tools[0].ToolName.ShouldBe("mcp_pw_read_page");
        result.Tools[0].Effect.ShouldBe(ToolEffect.Read);
        result.Tools[1].ToolName.ShouldBe("mcp_pw_click_el");
        result.Tools[1].Effect.ShouldBe(ToolEffect.Write);
        result.Tools[2].ToolName.ShouldBe("mcp_pw_drop_db");
        result.Tools[2].Effect.ShouldBe(ToolEffect.Destructive);
    }

    [Fact]
    public async Task call_tool_supports_sse_stream_and_custom_header_auth()
    {
        string? seenHeader = null;

        var transport = new StubTransport(async req =>
        {
            if (req.Headers.TryGetValues("X-API-Key", out var vals))
                seenHeader = vals.FirstOrDefault();

            var body = await req.Content!.ReadAsStringAsync();
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var method = doc.RootElement.GetProperty("method").GetString()!;

            if (method == "initialize")
            {
                var id = doc.RootElement.GetProperty("id").GetInt32();
                return JsonResponse($$"""{"jsonrpc":"2.0","id":{{id}},"result":{"protocolVersion":"2025-03-26","capabilities":{} } }""");
            }
            if (method == "notifications/initialized")
                return new HttpResponseMessage(HttpStatusCode.NoContent);

            if (method == "tools/call")
            {
                var id = doc.RootElement.GetProperty("id").GetInt32();
                var sse = $"event: message\ndata: {{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"isError\":false,\"content\":[{{\"type\":\"text\",\"text\":\"hello sse\"}}]}}}}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                };
            }

            throw new InvalidOperationException($"Unexpected method {method}");
        });

        var client = new McpHttpClient(transport);
        var server = new McpServer
        {
            Id = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            Slug = "crm",
            Name = "CRM",
            Url = "https://crm.example.com/mcp",
            AuthKind = McpAuthKind.Header,
            AuthHeaderName = "X-API-Key",
            Enabled = true,
        };

        var result = await client.CallToolAsync(server, "api-secret", [], "lookup", "{\"id\":1}", CancellationToken.None);

        seenHeader.ShouldBe("api-secret");
        result.IsError.ShouldBeFalse();
        result.Content.ShouldBe("hello sse");
    }

    [Fact]
    public async Task call_tool_extracts_image_blocks_and_mcp_dynamic_tool_attaches_them_to_chat()
    {
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var b64 = Convert.ToBase64String(pngBytes);
        var transport = new StubTransport(async req =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var method = doc.RootElement.GetProperty("method").GetString();
            var id = doc.RootElement.TryGetProperty("id", out var idProp) ? idProp.GetInt32() : 0;

            if (method == "initialize")
                return JsonResponse(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result = new { protocolVersion = "2025-03-26" } }));
            if (method == "notifications/initialized")
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            if (method == "tools/call")
            {
                return JsonResponse(JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id,
                    result = new
                    {
                        isError = false,
                        content = new object[]
                        {
                            new { type = "text", text = "Screenshot captured." },
                            new { type = "image", mimeType = "image/png", data = b64 },
                        },
                    },
                }));
            }
            throw new InvalidOperationException($"Unexpected method {method}");
        });

        var client = new McpHttpClient(transport);
        var server = new McpServer
        {
            Id = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            Slug = "playwright",
            Name = "Playwright",
            Url = "https://playwright.example.com/mcp",
            Enabled = true,
        };

        var extracted = await client.CallToolAsync(server, null, [], "browser_take_screenshot", "{}", CancellationToken.None);
        extracted.IsError.ShouldBeFalse();
        extracted.Content.ShouldContain("Screenshot captured.");
        extracted.Content.ShouldContain("[image: image/png]");
        extracted.Images.ShouldNotBeNull().ShouldHaveSingleItem().Base64Data.ShouldBe(b64);

        var spec = new McpToolSpec("browser_take_screenshot", "mcp_playwright_browser_take_screenshot", "", "{}", Meshstead.Tools.ToolEffect.Write, false, false);
        var tool = new McpDynamicTool(server, spec);
        var files = new InMemoryArtifactFiles();
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton<Meshstead.Artifacts.IArtifactFileStore>(files)
            .AddSingleton(new Meshstead.Artifacts.ArtifactSettings())
            .BuildServiceProvider();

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

        var toolResult = await tool.ToToolResultAsync(extracted, ctx, services, Visibility.Of(Workspaces.For(ctx).Scope), CancellationToken.None);
        toolResult.Outcome.ShouldBe(ToolOutcome.Succeeded);
        toolResult.Content.ShouldContain("Attached 1 image(s) in chat");
        var fileOutput = toolResult.Outputs.ShouldHaveSingleItem().ShouldBeOfType<Meshstead.Tools.FileOutput>();
        fileOutput.Title.ShouldBe("screenshot.png");
        fileOutput.FileExtension.ShouldBe(".png");
        files.Stored.ShouldContainKey(fileOutput.ArtifactId);
        files.Stored[fileOutput.ArtifactId].ShouldBe(pngBytes);
    }

    private sealed class InMemoryArtifactFiles : Meshstead.Artifacts.IArtifactFileStore
    {
        public Dictionary<string, byte[]> Stored { get; } = new(StringComparer.Ordinal);

        public async Task<Meshstead.Artifacts.StoredFile?> WriteAsync(Guid threadId, string artifactId, Stream source, long maxBytes, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            await source.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();
            if (bytes.Length > maxBytes) return null;
            Stored[artifactId] = bytes;
            return new Meshstead.Artifacts.StoredFile(bytes.Length, "sha256");
        }

        public Task<Stream?> OpenReadAsync(Guid threadId, string artifactId, CancellationToken ct) =>
            Task.FromResult<Stream?>(Stored.TryGetValue(artifactId, out var b) ? new MemoryStream(b, writable: false) : null);

        public Task DeleteAsync(Guid threadId, string artifactId)
        {
            Stored.Remove(artifactId);
            return Task.CompletedTask;
        }

        public Task DeleteThreadAsync(Guid threadId)
        {
            Stored.Clear();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task transient_503_on_initialize_retries_and_succeeds()
    {
        var initAttempts = 0;
        var transport = new StubTransport(async req =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var method = doc.RootElement.GetProperty("method").GetString();
            var id = doc.RootElement.TryGetProperty("id", out var idProp) ? idProp.GetInt32() : 0;

            if (method == "initialize")
            {
                initAttempts++;
                if (initAttempts == 1)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                return JsonResponse(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result = new { protocolVersion = "2025-03-26" } }));
            }
            if (method == "notifications/initialized")
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            if (method == "tools/list")
            {
                return JsonResponse(JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id,
                    result = new { tools = new[] { new { name = "ping", description = "Ping" } } },
                }));
            }
            throw new InvalidOperationException($"Unexpected method {method}");
        });

        var options = Options.Create(new McpStdioOptions { HttpTransientRetries = 2 });
        var client = new McpHttpClient(transport, options: options);
        var sync = await client.DiscoverToolsAsync("demo", "Demo", new Uri("https://mcp.example.com/mcp"), McpAuthKind.None, null, null, [], CancellationToken.None);

        initAttempts.ShouldBe(2);
        sync.Tools.ShouldHaveSingleItem().RemoteName.ShouldBe("ping");
    }

    [Fact]
    public async Task http_call_does_not_retry_tools_call_and_trips_circuit_breaker_on_503()
    {
        var toolCallAttempts = 0;
        var return503 = true;
        var transport = new StubTransport(async req =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var method = doc.RootElement.GetProperty("method").GetString();
            var id = doc.RootElement.TryGetProperty("id", out var idProp) ? idProp.GetInt32() : 0;

            if (method == "initialize")
                return JsonResponse(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result = new { protocolVersion = "2025-03-26" } }));
            if (method == "notifications/initialized")
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            if (method == "tools/call")
            {
                toolCallAttempts++;
                if (return503)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                return JsonResponse(JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id,
                    result = new { isError = false, content = new[] { new { type = "text", text = "ok\u200B!" } } },
                }));
            }
            throw new InvalidOperationException($"Unexpected method {method}");
        });

        var options = new McpStdioOptions
        {
            HttpTransientRetries = 2,
            CircuitBreakerFailureThreshold = 2,
            CircuitBreakerOpenDuration = TimeSpan.FromSeconds(10),
        };
        var health = new McpHealthTracker(options, TimeProvider.System);
        var client = new McpHttpClient(transport, health, Options.Create(options));
        var server = new McpServer
        {
            Id = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            Slug = "http_flaky",
            Name = "HTTP Flaky",
            Url = "https://mcp.example.com/mcp",
            Enabled = true,
        };

        // Two failed tools/call attempts -> each calls tools/call exactly ONCE (no auto-retry on tools/call!) and trips breaker
        await Should.ThrowAsync<McpClientException>(() => client.CallToolAsync(server, null, [], "ping", "{}", CancellationToken.None));
        await Should.ThrowAsync<McpClientException>(() => client.CallToolAsync(server, null, [], "ping", "{}", CancellationToken.None));
        toolCallAttempts.ShouldBe(2);

        // 3rd call is short-circuited by breaker
        var openEx = await Should.ThrowAsync<McpClientException>(() => client.CallToolAsync(server, null, [], "ping", "{}", CancellationToken.None));
        openEx.Message.ShouldContain("temporarily paused");
        toolCallAttempts.ShouldBe(2);

        // Reset server health and recover; verify invisible Unicode is stripped
        return503 = false;
        health.ResetServer(new OrgId(server.OrgId), server.Slug);
        var res = await client.CallToolAsync(server, null, [], "ping", "{}", CancellationToken.None);
        res.Content.ShouldBe("ok!");
    }
}
