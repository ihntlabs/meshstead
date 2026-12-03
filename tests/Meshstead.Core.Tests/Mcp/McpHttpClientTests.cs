using System.Net;
using System.Text;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;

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
}
