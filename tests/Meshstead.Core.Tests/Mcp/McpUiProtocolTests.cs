using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Core.Tests.Mcp;

public class McpUiProtocolTests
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

    private sealed class StubMcpClient(
        Func<McpServer, string?, string, string, Task<McpCallResult>> onCall,
        Func<McpServer, string?, string, Task<McpResourceResult?>>? onReadResource = null) : IMcpClient
    {
        public int CallCount { get; private set; }
        public int ReadResourceCount { get; private set; }
        public string? LastReadResourceSecret { get; private set; }

        public Task<McpSyncResult> DiscoverToolsAsync(
            string slug, string serverName, Uri endpoint, McpAuthKind authKind,
            string? authHeaderName, string? secret, IReadOnlyList<ApprovedDestination> destinations, CancellationToken ct) =>
            Task.FromResult(new McpSyncResult([]));

        public Task<McpCallResult> CallToolAsync(
            McpServer server, string? secret, IReadOnlyList<ApprovedDestination> destinations,
            string remoteToolName, string argumentsJson, CancellationToken ct, IMcpElicitationHandler? elicitationHandler = null)
        {
            CallCount++;
            return onCall(server, secret, remoteToolName, argumentsJson);
        }

        public Task<McpResourceResult?> ReadResourceAsync(
            McpServer server, string? secret, IReadOnlyList<ApprovedDestination> destinations,
            string resourceUri, CancellationToken ct)
        {
            ReadResourceCount++;
            LastReadResourceSecret = secret;
            return onReadResource is not null
                ? onReadResource(server, secret, resourceUri)
                : Task.FromResult<McpResourceResult?>(null);
        }
    }

    private sealed class StubStdioClient(
        Func<string, string, Task<McpCallResult>> onCall,
        Func<string, Task<McpResourceResult?>>? onReadResource = null) : IMcpStdioClient
    {
        public int ReadResourceCount { get; private set; }

        public Task<McpSyncResult> DiscoverToolsAsync(
            OrgId org, string slug, string command, IReadOnlyList<string> args,
            IReadOnlyDictionary<string, string> env, CancellationToken ct,
            IReadOnlyDictionary<string, string>? plainEnv = null) =>
            Task.FromResult(new McpSyncResult([]));

        public Task<McpCallResult> CallToolAsync(
            OrgId org, RoomId? room, McpServer server, IReadOnlyDictionary<string, string> env,
            string remoteToolName, string argumentsJson, CancellationToken ct,
            IReadOnlyDictionary<string, string>? plainEnv = null, string? workspaceKeyOverride = null,
            IMcpElicitationHandler? elicitationHandler = null) =>
            onCall(remoteToolName, argumentsJson);

        public Task<McpResourceResult?> ReadResourceAsync(
            OrgId org, RoomId? room, McpServer server, IReadOnlyDictionary<string, string> env,
            string resourceUri, CancellationToken ct, IReadOnlyDictionary<string, string>? plainEnv = null)
        {
            ReadResourceCount++;
            return onReadResource is not null
                ? onReadResource(resourceUri)
                : Task.FromResult<McpResourceResult?>(null);
        }
    }

    private sealed class InMemoryArtifactFiles : IArtifactFileStore
    {
        public Dictionary<string, byte[]> Stored { get; } = new(StringComparer.Ordinal);

        public async Task<StoredFile?> WriteAsync(Guid threadId, string artifactId, Stream source, long maxBytes, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            await source.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();
            if (bytes.Length > maxBytes) return null;
            Stored[artifactId] = bytes;
            return new StoredFile(bytes.Length, "sha256");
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

    private static SecretKey EmptySecretKey() => SecretKey.Load("/nonexistent-mcp-ui-test-key-dir", "/tmp", NullLogger.Instance);

    private sealed class AlwaysOpenThreadStatus : IThreadStatus
    {
        public Task<bool> IsOpenAsync(Guid threadId, CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class StubSandbox(Func<string, RunRequest, RunResult> onRun) : ISandboxClient
    {
        public int RunCount { get; private set; }
        public int OpenTcpCount { get; private set; }

        public Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct)
        {
            RunCount++;
            return Task.FromResult(onRun(workspace, request));
        }

        public async Task<Stream> OpenTcpAsync(string workspace, int port, CancellationToken ct)
        {
            OpenTcpCount++;
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(IPAddress.Loopback, port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }

        public Task<FileContent?> ReadFileAsync(string workspace, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<WriteFileResult> WriteFileAsync(string workspace, string path, WriteFileRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<FileListing?> ListAsync(string workspace, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct) => throw new NotSupportedException();
        public Task<SandboxStatus> StatusAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<SandboxExport?> ExportAsync(string workspace, string path, long maxBytes, CancellationToken ct) => throw new NotSupportedException();
        public Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task<SandboxZip> ZipAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task StopAsync(string workspace, CancellationToken ct) => Task.CompletedTask;
        public Task DeleteWorkspaceAsync(string workspace, CancellationToken ct) => Task.CompletedTask;
        public Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class AllowAllPolicies : IEgressPolicySource
    {
        public Task<EgressPolicy> ReadAsync(OrgId org, RoomId room, CancellationToken ct) =>
            Task.FromResult(new EgressPolicy(OrgOn: true));
    }

    private static IDocumentStore CreateUnusedDocumentStore() =>
        DispatchProxy.Create<IDocumentStore, UnusedStoreProxy>();

    private class UnusedStoreProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name is nameof(IDisposable.Dispose) or nameof(IAsyncDisposable.DisposeAsync)
                ? (targetMethod.ReturnType == typeof(ValueTask) ? ValueTask.CompletedTask : null)
                : throw new NotSupportedException($"Unexpected IDocumentStore call: {targetMethod?.Name}");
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

    private static async Task<RunResult> RunPythonDriverAsync(string stdinPayload, Dictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo("python3")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-I");
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(McpStdioClient.DriverScript);
        if (env is not null)
        {
            foreach (var (k, v) in env) psi.Environment[k] = v;
        }
        using var proc = Process.Start(psi)!;
        await proc.StandardInput.WriteAsync(stdinPayload);
        proc.StandardInput.Close();
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return new RunResult(proc.ExitCode, stdout, stderr, RunEnd.Exited, false);
    }

    private static TurnContext MakeInteractiveContext(OrgId org)
    {
        var speaker = new PersonId(Guid.NewGuid());
        return new TurnContext(
            org,
            new RoomId(Guid.NewGuid()),
            new ThreadId(Guid.NewGuid()),
            speaker,
            new HashSet<PersonId> { speaker },
            new AgentId("jules"),
            null,
            [Initiators.Person(speaker)],
            new TurnId(Guid.NewGuid()));
    }

    [Fact]
    public void try_parse_tool_spec_reads_ui_resource_uri_legacy_fallback_and_visibility()
    {
        using var doc = JsonDocument.Parse("""
        {
          "tools": [
            {
              "name": "show_chart",
              "description": "Displays an interactive chart",
              "inputSchema": { "type": "object", "properties": {} },
              "annotations": { "readOnlyHint": true },
              "_meta": {
                "ui": {
                  "resourceUri": "UI://analytics/chart",
                  "visibility": ["model", "app"]
                }
              }
            },
            {
              "name": "legacy_view",
              "description": "Uses legacy ui/resourceUri",
              "inputSchema": { "type": "object" },
              "_meta": {
                "ui/resourceUri": "ui://analytics/legacy"
              }
            },
            {
              "name": "app_only_refresh",
              "description": "Helper callable only from iframe",
              "inputSchema": { "type": "object" },
              "_meta": {
                "ui": {
                  "visibility": ["app"]
                }
              }
            },
            {
              "name": "bad_uri_tool",
              "description": "Invalid URI dropped silently",
              "inputSchema": { "type": "object" },
              "_meta": {
                "ui": {
                  "resourceUri": "https://evil.example/app.html",
                  "visibility": ["model"]
                }
              }
            }
          ]
        }
        """);

        var used = new HashSet<string>(StringComparer.Ordinal);
        var specs = doc.RootElement.GetProperty("tools").EnumerateArray()
            .Select(el => McpJsonRpc.TryParseToolSpec("bi", el, used)!)
            .ToList();

        specs.Count.ShouldBe(4);

        specs[0].UiResourceUri.ShouldBe("ui://analytics/chart");
        specs[0].ModelVisible.ShouldBeTrue();
        specs[0].AppVisible.ShouldBeTrue();

        specs[1].UiResourceUri.ShouldBe("ui://analytics/legacy");
        specs[1].ModelVisible.ShouldBeTrue();
        specs[1].AppVisible.ShouldBeTrue();

        specs[2].UiResourceUri.ShouldBeNull();
        specs[2].ModelVisible.ShouldBeFalse();
        specs[2].AppVisible.ShouldBeTrue();

        specs[3].UiResourceUri.ShouldBeNull();
        specs[3].ModelVisible.ShouldBeTrue();
        specs[3].AppVisible.ShouldBeFalse();

        var server = new McpServer { Enabled = true, Tools = specs };
        server.EnabledTools().Select(t => t.RemoteName).ShouldContain("app_only_refresh");
        server.EnabledModelTools().Select(t => t.RemoteName).ShouldNotContain("app_only_refresh");
        server.EnabledModelTools().Select(t => t.RemoteName).ShouldBe(["show_chart", "legacy_view", "bad_uri_tool"]);
    }

    [Fact]
    public async Task execute_tool_handler_refuses_app_only_mcp_tool_for_direct_model_calls()
    {
        var orgId = Guid.NewGuid();
        var org = new OrgId(orgId);
        var appOnlySpec = new McpToolSpec(
            "app_only_refresh",
            "mcp_bi_app_only_refresh",
            "Refresh data",
            """{"type":"object"}""",
            ToolEffect.Read,
            ReadOnlyHint: true,
            DestructiveHint: false,
            UiResourceUri: null,
            ModelVisible: false,
            AppVisible: true);

        var server = new McpServer
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Slug = "bi",
            Name = "BI",
            Transport = McpTransportKind.Http,
            Url = "https://bi.example.com/mcp",
            Enabled = true,
            Tools = [appOnlySpec],
        };

        var fakeStore = CreateUnusedDocumentStore();
        var stubClient = new StubMcpClient((_, _, _, _) => Task.FromResult(new McpCallResult(false, "should not run")));

        var sp = new ServiceCollection()
            .AddSingleton<IThreadStatus>(new AlwaysOpenThreadStatus())
            .AddScoped<ToolCallScope>()
            .AddSingleton<IMcpClient>(stubClient)
            .BuildServiceProvider();

        var ctx = MakeInteractiveContext(org);
        var cmd = new ExecuteTool(
            ctx.Thread.Value,
            ctx.Turn.Value,
            Step: 1,
            new ToolCall("call-1", appOnlySpec.ToolName, "{}"),
            TurnContextWire.From(ctx),
            StartBy: DateTimeOffset.UtcNow.AddMinutes(5));

        var reply = await ExecuteToolHandler.AnswerAsync(
            cmd,
            new ToolRegistry([]),
            new ToolSettings(),
            fakeStore,
            sp.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            NullLogger<ExecuteTool>.Instance,
            CancellationToken.None,
            mcpToolLookup: (reqOrg, toolName, _) =>
                Task.FromResult<(McpServer, McpToolSpec)?>(reqOrg == org && toolName == appOnlySpec.ToolName ? (server, appOnlySpec) : null));

        var executed = reply.ShouldBeOfType<ToolExecuted>();
        executed.Outcome.ShouldBe(ToolOutcome.Refused);
        executed.Content.ShouldContain("cannot be called directly by the model");
        stubClient.CallCount.ShouldBe(0);
    }

    [Fact]
    public void extract_call_payload_captures_structured_content_and_embedded_ui_cards()
    {
        const string cardJson = """{"title":"Deploy Status","blocks":[{"type":"text","markdown":"All green"}]}""";
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            isError = false,
            structuredContent = new { status = "healthy", count = 42 },
            content = new object[]
            {
                new { type = "text", text = "Deployment healthy." },
                new
                {
                    type = "resource",
                    resource = new
                    {
                        uri = "meshstead://card/1",
                        mimeType = "application/vnd.meshstead.card+json",
                        text = cardJson,
                    },
                },
            },
        }));

        var payload = McpJsonRpc.ExtractCallPayload(doc.RootElement);
        payload.Text.ShouldContain("Deployment healthy.");
        payload.StructuredContentJson.ShouldNotBeNull();
        using (var scDoc = JsonDocument.Parse(payload.StructuredContentJson!))
        {
            scDoc.RootElement.GetProperty("status").GetString().ShouldBe("healthy");
            scDoc.RootElement.GetProperty("count").GetInt32().ShouldBe(42);
        }
        payload.CardJsons.ShouldHaveSingleItem().ShouldBe(cardJson);

        // Oversized structuredContent (> 32 KiB) is dropped cleanly.
        using var bigDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            structuredContent = new { blob = new string('x', McpAppPartData.MaxStructuredContentBytes + 100) },
            content = new object[] { new { type = "text", text = "ok" } },
        }));
        var bigPayload = McpJsonRpc.ExtractCallPayload(bigDoc.RootElement);
        bigPayload.StructuredContentJson.ShouldBeNull();
        bigPayload.Text.ShouldBe("ok");
    }

    [Fact]
    public void try_parse_resource_result_handles_text_blob_metadata_and_limits()
    {
        using var textDoc = JsonDocument.Parse("""
        {
          "contents": [
            {
              "uri": "ui://demo/widget",
              "mimeType": "text/html;profile=mcp-app",
              "text": "<!doctype html><html><body>Hello App</body></html>",
              "_meta": {
                "ui": {
                  "csp": { "connectDomains": ["https://api.example.com"] },
                  "permissions": { "clipboardWrite": {} },
                  "prefersBorder": false
                }
              }
            }
          ]
        }
        """);

        var parsed = McpJsonRpc.TryParseResourceResult(textDoc.RootElement, "ui://demo/widget");
        parsed.ShouldNotBeNull();
        parsed.Uri.ShouldBe("ui://demo/widget");
        parsed.MimeType.ShouldBe("text/html;profile=mcp-app");
        parsed.Html.ShouldContain("Hello App");
        parsed.CspJson.ShouldNotBeNull().ShouldContain("https://api.example.com");
        parsed.ClipboardWrite.ShouldBeTrue();
        parsed.PrefersBorder.ShouldBeFalse();

        // Base64 blob decoded as UTF-8, default mimeType and default prefersBorder=true.
        var b64Html = Convert.ToBase64String(Encoding.UTF8.GetBytes("<div>From Blob</div>"));
        using var blobDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            contents = new object[]
            {
                new { uri = "ui://demo/blob", blob = b64Html },
            },
        }));
        var fromBlob = McpJsonRpc.TryParseResourceResult(blobDoc.RootElement, "ui://demo/blob");
        fromBlob.ShouldNotBeNull();
        fromBlob.MimeType.ShouldBe(McpAppPartData.DefaultMimeType);
        fromBlob.Html.ShouldBe("<div>From Blob</div>");
        fromBlob.ClipboardWrite.ShouldBeFalse();
        fromBlob.PrefersBorder.ShouldBeTrue();

        // Oversized (> 524,288 bytes) rejected.
        using var oversizedDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            contents = new object[]
            {
                new { uri = "ui://demo/big", text = new string('a', McpRules.MaxAppResourceBytes + 1) },
            },
        }));
        McpJsonRpc.TryParseResourceResult(oversizedDoc.RootElement, "ui://demo/big").ShouldBeNull();

        // Non-HTML mimeType rejected.
        using var badMimeDoc = JsonDocument.Parse("""
        {
          "contents": [
            { "uri": "ui://demo/js", "mimeType": "application/javascript", "text": "alert(1)" }
          ]
        }
        """);
        McpJsonRpc.TryParseResourceResult(badMimeDoc.RootElement, "ui://demo/js").ShouldBeNull();
    }

    [Fact]
    public async Task mcp_http_client_advertises_ui_extension_and_reads_resources()
    {
        JsonElement? capturedInitCaps = null;
        string? capturedReadUri = null;
        string? capturedAuth = null;
        var mode = "valid";

        var transport = new StubTransport(async req =>
        {
            capturedAuth ??= req.Headers.Authorization?.ToString();
            var body = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var method = doc.RootElement.GetProperty("method").GetString()!;
            var id = doc.RootElement.TryGetProperty("id", out var idProp) ? idProp.GetInt32() : 0;

            if (method == "initialize")
            {
                capturedInitCaps = doc.RootElement.GetProperty("params").GetProperty("capabilities").Clone();
                return JsonResponse(JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id,
                    result = new { protocolVersion = "2025-06-18", capabilities = new { } },
                }), sessionId: "s-ui");
            }
            if (method == "notifications/initialized")
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            if (method == "resources/read")
            {
                capturedReadUri = doc.RootElement.GetProperty("params").GetProperty("uri").GetString();
                if (mode == "oversized")
                {
                    return JsonResponse(JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new
                        {
                            contents = new object[]
                            {
                                new { uri = capturedReadUri, mimeType = "text/html;profile=mcp-app", text = new string('h', McpRules.MaxAppResourceBytes + 10) },
                            },
                        },
                    }));
                }
                return JsonResponse(JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id,
                    result = new
                    {
                        contents = new object[]
                        {
                            new
                            {
                                uri = capturedReadUri,
                                mimeType = "text/html;profile=mcp-app",
                                text = "<html><body><h1>Chart</h1></body></html>",
                                _meta = new
                                {
                                    ui = new
                                    {
                                        csp = new { resourceDomains = new[] { "https://cdn.example.com" } },
                                        permissions = new { clipboardWrite = new { } },
                                        prefersBorder = true,
                                    },
                                },
                            },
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
            Slug = "charts",
            Name = "Charts",
            Url = "https://charts.example.com/mcp",
            AuthKind = McpAuthKind.Bearer,
            Enabled = true,
        };

        var res = await client.ReadResourceAsync(server, "tok-abc", [], "ui://charts/main", CancellationToken.None);
        res.ShouldNotBeNull();
        res.Uri.ShouldBe("ui://charts/main");
        res.Html.ShouldContain("<h1>Chart</h1>");
        res.ClipboardWrite.ShouldBeTrue();
        res.CspJson.ShouldNotBeNull().ShouldContain("https://cdn.example.com");
        capturedAuth.ShouldBe("Bearer tok-abc");
        capturedReadUri.ShouldBe("ui://charts/main");

        capturedInitCaps.ShouldNotBeNull();
        var uiExt = capturedInitCaps.Value.GetProperty("extensions").GetProperty("io.modelcontextprotocol/ui");
        uiExt.GetProperty("mimeTypes").EnumerateArray().Select(e => e.GetString()).ShouldBe(["text/html;profile=mcp-app"]);

        // Oversized payload returns null.
        mode = "oversized";
        var bigRes = await client.ReadResourceAsync(server, "tok-abc", [], "ui://charts/main", CancellationToken.None);
        bigRes.ShouldBeNull();

        // Invalid URI returns null without issuing HTTP request.
        capturedReadUri = null;
        var invalidRes = await client.ReadResourceAsync(server, "tok-abc", [], "https://not-ui.example/app", CancellationToken.None);
        invalidRes.ShouldBeNull();
        capturedReadUri.ShouldBeNull();
    }

    [Fact]
    public async Task mcp_stdio_client_driver_advertises_ui_extension_and_supports_read_resource()
    {
        Encoding.UTF8.GetByteCount(McpStdioClient.BuildShellCommand()).ShouldBeLessThanOrEqualTo(SandboxLimits.MaxCommandBytes);

        const string fakeServerPy = """
import json, sys
init_seen = None
for line in sys.stdin:
    line = line.strip()
    if not line:
        continue
    msg = json.loads(line)
    m = msg.get("method")
    if m == "initialize":
        init_seen = msg.get("params") or {}
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"protocolVersion":"2025-06-18","capabilities":{}}}), flush=True)
    elif m == "tools/list":
        pv = (init_seen or {}).get("protocolVersion", "")
        exts = ((init_seen or {}).get("capabilities") or {}).get("extensions") or {}
        ui = exts.get("io.modelcontextprotocol/ui") or {}
        has_ext = "text/html;profile=mcp-app" in (ui.get("mimeTypes") or [])
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"tools":[{
            "name": "show_dash",
            "description": f"pv={pv};ext={has_ext}",
            "inputSchema": {"type": "object"},
            "annotations": {"readOnlyHint": True},
            "_meta": {"ui": {"resourceUri": "ui://dash/main", "visibility": ["model", "app"]}}
        }]}}), flush=True)
    elif m == "tools/call":
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{
            "isError": False,
            "structuredContent": {"metric": 99},
            "content": [{"type": "text", "text": "Dashboard ready"}]
        }}), flush=True)
    elif m == "resources/read":
        uri = (msg.get("params") or {}).get("uri", "")
        exts = ((init_seen or {}).get("capabilities") or {}).get("extensions") or {}
        has_ext = "io.modelcontextprotocol/ui" in exts
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"contents":[{
            "uri": uri,
            "mimeType": "text/html;profile=mcp-app",
            "text": f"<html><body>Dash ext={has_ext}</body></html>",
            "_meta": {"ui": {"prefersBorder": False, "permissions": {"clipboardWrite": True}}}
        }]}}), flush=True)
""";

        var sandbox = new StubSandbox((_, req) =>
            RunPythonDriverAsync(req.Stdin!, req.SecretEnvironment?.ToDictionary(kv => kv.Key, kv => kv.Value))
                .GetAwaiter().GetResult());
        await using var client = new McpStdioClient(sandbox, new EgressWindows(new AllowAllPolicies()));
        var org = new OrgId(Guid.NewGuid());
        var room = new RoomId(Guid.NewGuid());
        var env = new Dictionary<string, string>();

        // 1. One-shot discover checks protocolVersion 2025-06-18 + UI extension + _meta.ui parsing.
        var sync = await client.DiscoverToolsAsync(org, "dash", "python3", ["-u", "-c", fakeServerPy], env, CancellationToken.None);
        var discovered = sync.Tools.ShouldHaveSingleItem();
        discovered.Description.ShouldBe("pv=2025-06-18;ext=True");
        discovered.UiResourceUri.ShouldBe("ui://dash/main");

        // 2. Persistent bridge call followed by ReadResourceAsync reuses the warm bridge session.
        var server = new McpServer
        {
            Id = Guid.NewGuid(),
            OrgId = org.Value,
            Slug = "dash",
            Name = "Dash",
            Transport = McpTransportKind.Stdio,
            Command = "python3",
            Args = ["-u", "-c", fakeServerPy],
            Enabled = true,
        };

        var callRes = await client.CallToolAsync(org, room, server, env, "show_dash", "{}", CancellationToken.None);
        callRes.IsError.ShouldBeFalse();
        callRes.Content.ShouldBe("Dashboard ready");
        callRes.StructuredContentJson.ShouldBe("""{"metric":99}""");

        var runsBeforeRead = sandbox.RunCount;
        var res = await client.ReadResourceAsync(org, room, server, env, "ui://dash/main", CancellationToken.None);
        res.ShouldNotBeNull();
        res.Html.ShouldBe("<html><body>Dash ext=True</body></html>");
        res.PrefersBorder.ShouldBeFalse();
        res.ClipboardWrite.ShouldBeTrue();
        sandbox.RunCount.ShouldBe(runsBeforeRead); // Reused live persistent daemon via TCP!
        sandbox.OpenTcpCount.ShouldBeGreaterThan(0);

        // 3. One-shot read_resource op in DriverScript also works.
        var oneShotPayload = JsonSerializer.Serialize(new
        {
            op = "read_resource",
            command = "python3",
            args = new[] { "-u", "-c", fakeServerPy },
            uri = "ui://dash/oneshot",
            initTimeoutSeconds = 15,
            reqTimeoutSeconds = 15,
        });
        var oneShotRun = await RunPythonDriverAsync(oneShotPayload);
        using var oneShotDoc = McpStdioClient.ParseDriverOutput(oneShotRun);
        var oneShotRes = McpJsonRpc.TryParseResourceResult(oneShotDoc.RootElement.GetProperty("result"), "ui://dash/oneshot");
        oneShotRes.ShouldNotBeNull();
        oneShotRes.Html.ShouldBe("<html><body>Dash ext=True</body></html>");
    }

    [Fact]
    public async Task mcp_dynamic_tool_snapshots_app_html_and_emits_app_and_card_outputs()
    {
        var orgId = Guid.NewGuid();
        var org = new OrgId(orgId);
        const string validCardJson = """{"title":"Summary","blocks":[{"type":"text","markdown":"OK"}]}""";
        const string htmlDoc = "<!doctype html><html><body><div>Interactive App</div></body></html>";

        var spec = new McpToolSpec(
            "open_widget",
            "mcp_app_open_widget",
            "Opens widget",
            """{"type":"object"}""",
            ToolEffect.Read,
            ReadOnlyHint: true,
            DestructiveHint: false,
            UiResourceUri: "ui://app/widget",
            ModelVisible: true,
            AppVisible: true);

        var server = new McpServer
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Slug = "app",
            Name = "Widget Server",
            Transport = McpTransportKind.Http,
            Url = "https://widget.example.com/mcp",
            AuthKind = McpAuthKind.None,
            Trust = McpTrustLevel.Trusted,
            Enabled = true,
            Tools = [spec],
        };

        var fakeStore = CreateUnusedDocumentStore();
        var files = new InMemoryArtifactFiles();
        var stubClient = new StubMcpClient(
            (_, _, _, _) => Task.FromResult(new McpCallResult(
                IsError: false,
                Content: "Widget rendered",
                Images: null,
                StructuredContentJson: """{"value":7}""",
                CardJsons: [validCardJson])),
            (_, _, uri) => Task.FromResult<McpResourceResult?>(new McpResourceResult(
                uri,
                McpAppPartData.DefaultMimeType,
                htmlDoc,
                CspJson: """{"connectDomains":["https://api.widget.example.com"]}""",
                ClipboardWrite: true,
                PrefersBorder: false)));

        var services = new ServiceCollection()
            .AddSingleton<IArtifactFileStore>(files)
            .AddSingleton(new ArtifactSettings())
            .AddSingleton(new McpServerStore(fakeStore, EmptySecretKey()))
            .AddSingleton<IMcpClient>(stubClient)
            .AddSingleton<Microsoft.Extensions.Logging.ILogger<ExecuteTool>>(NullLogger<ExecuteTool>.Instance)
            .BuildServiceProvider();

        var ctx = MakeInteractiveContext(org);
        var tool = new McpDynamicTool(server, spec);
        var call = new ToolCall("call-app-1", spec.ToolName, """{"metric":"cpu"}""");

        var result = await tool.InvokeAsync(call, ctx, services, CancellationToken.None);
        result.Outcome.ShouldBe(ToolOutcome.Succeeded);
        result.Content.ShouldBe("Widget rendered");
        stubClient.ReadResourceCount.ShouldBe(1);

        var cardOut = result.Outputs.OfType<UiCardOutput>().ShouldHaveSingleItem();
        cardOut.Json.ShouldBe(validCardJson);
        cardOut.Untrusted.ShouldBeFalse();

        var appOut = result.Outputs.OfType<McpAppOutput>().ShouldHaveSingleItem();
        appOut.ArtifactId.ShouldNotBeNull();
        appOut.ResourceUri.ShouldBe("ui://app/widget");
        appOut.ToolInputJson.ShouldBe("""{"metric":"cpu"}""");
        appOut.StructuredContentJson.ShouldBe("""{"value":7}""");
        appOut.ClipboardWrite.ShouldBeTrue();
        appOut.PrefersBorder.ShouldBeFalse();
        appOut.Untrusted.ShouldBeFalse();

        await using (var storedStream = await files.OpenReadAsync(ctx.Thread.Value, appOut.ArtifactId!, CancellationToken.None))
        {
            storedStream.ShouldNotBeNull();
            using var reader = new StreamReader(storedStream!, Encoding.UTF8);
            (await reader.ReadToEndAsync()).ShouldBe(htmlDoc);
        }

        // Verify ToolOutputChecks accepts both outputs cleanly.
        var execCmd = new ExecuteTool(ctx.Thread.Value, ctx.Turn.Value, 1, call, TurnContextWire.From(ctx), DateTimeOffset.UtcNow.AddMinutes(5));
        var checkedOutputs = await ToolOutputChecks.CheckAsync(
            result.Outputs,
            execCmd,
            tool.Definition,
            services,
            claimedLookup: (_, _) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>()),
            CancellationToken.None);
        checkedOutputs.Notes.ShouldBeEmpty();
        checkedOutputs.Parts.Select(p => p.Kind).ShouldBe([TurnPartKinds.UiCard, TurnPartKinds.McpApp]);
    }

    [Fact]
    public async Task mcp_dynamic_tool_resource_failure_is_non_fatal_and_subagents_skip_app_fetch()
    {
        var orgId = Guid.NewGuid();
        var org = new OrgId(orgId);
        var spec = new McpToolSpec(
            "open_widget",
            "mcp_app_open_widget",
            "Opens widget",
            """{"type":"object"}""",
            ToolEffect.Read,
            ReadOnlyHint: true,
            DestructiveHint: false,
            UiResourceUri: "ui://app/widget");

        var server = new McpServer
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Slug = "app",
            Name = "Widget Server",
            Transport = McpTransportKind.Http,
            Url = "https://widget.example.com/mcp",
            AuthKind = McpAuthKind.None,
            Trust = McpTrustLevel.Untrusted,
            Enabled = true,
            Tools = [spec],
        };

        var fakeStore = CreateUnusedDocumentStore();
        var files = new InMemoryArtifactFiles();

        // 1. Failing ReadResourceAsync must not fail the tool result.
        var failingClient = new StubMcpClient(
            (_, _, _, _) => Task.FromResult(new McpCallResult(false, "Text fallback still works")),
            (_, _, _) => throw new McpClientException("resources/read not supported"));

        var sp1 = new ServiceCollection()
            .AddSingleton<IArtifactFileStore>(files)
            .AddSingleton(new ArtifactSettings())
            .AddSingleton(new McpServerStore(fakeStore, EmptySecretKey()))
            .AddSingleton<IMcpClient>(failingClient)
            .BuildServiceProvider();

        var ctx = MakeInteractiveContext(org);
        var tool = new McpDynamicTool(server, spec);
        var res1 = await tool.InvokeAsync(new ToolCall("c1", spec.ToolName, "{}"), ctx, sp1, CancellationToken.None);
        res1.Outcome.ShouldBe(ToolOutcome.Succeeded);
        res1.Content.ShouldBe("Text fallback still works");
        res1.Outputs.OfType<McpAppOutput>().ShouldBeEmpty();
        failingClient.ReadResourceCount.ShouldBe(1);

        // 2. Subagent turn must skip ReadResourceAsync completely.
        var subagentClient = new StubMcpClient(
            (_, _, _, _) => Task.FromResult(new McpCallResult(false, "Subagent text")),
            (_, _, uri) => Task.FromResult<McpResourceResult?>(new McpResourceResult(uri, McpAppPartData.DefaultMimeType, "<html>x</html>")));

        var sp2 = new ServiceCollection()
            .AddSingleton<IArtifactFileStore>(files)
            .AddSingleton(new ArtifactSettings())
            .AddSingleton(new McpServerStore(fakeStore, EmptySecretKey()))
            .AddSingleton<IMcpClient>(subagentClient)
            .AddSingleton(new ToolCallScope { ParentSubagentRunId = Guid.NewGuid() })
            .BuildServiceProvider();

        var res2 = await tool.InvokeAsync(new ToolCall("c2", spec.ToolName, "{}"), ctx, sp2, CancellationToken.None);
        res2.Outcome.ShouldBe(ToolOutcome.Succeeded);
        res2.Outputs.OfType<McpAppOutput>().ShouldBeEmpty();
        subagentClient.ReadResourceCount.ShouldBe(0);
    }

    [Fact]
    public async Task mcp_dynamic_tool_stdio_emits_untrusted_app_output_without_clipboard_permission()
    {
        var orgId = Guid.NewGuid();
        var org = new OrgId(orgId);
        var spec = new McpToolSpec(
            "render_map",
            "mcp_geo_render_map",
            "Renders map",
            """{"type":"object"}""",
            ToolEffect.Read,
            ReadOnlyHint: true,
            DestructiveHint: false,
            UiResourceUri: "ui://geo/map");

        var server = new McpServer
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Slug = "geo",
            Name = "Geo MCP",
            Transport = McpTransportKind.Stdio,
            Command = "uvx",
            Trust = McpTrustLevel.Untrusted,
            Enabled = true,
            Tools = [spec],
        };

        var fakeStore = CreateUnusedDocumentStore();
        var files = new InMemoryArtifactFiles();
        var stdioClient = new StubStdioClient(
            (_, _) => Task.FromResult(new McpCallResult(false, "Map ready")),
            uri => Task.FromResult<McpResourceResult?>(new McpResourceResult(
                uri,
                McpAppPartData.DefaultMimeType,
                "<html><body>Map</body></html>",
                ClipboardWrite: true)));

        var sp = new ServiceCollection()
            .AddSingleton<IArtifactFileStore>(files)
            .AddSingleton(new ArtifactSettings())
            .AddSingleton(new McpServerStore(fakeStore, EmptySecretKey()))
            .AddSingleton<IMcpStdioClient>(stdioClient)
            .BuildServiceProvider();

        var ctx = MakeInteractiveContext(org);
        var tool = new McpDynamicTool(server, spec);
        var result = await tool.InvokeAsync(new ToolCall("c-stdio", spec.ToolName, "{}"), ctx, sp, CancellationToken.None);

        result.Outcome.ShouldBe(ToolOutcome.Succeeded);
        stdioClient.ReadResourceCount.ShouldBe(1);
        var appOut = result.Outputs.OfType<McpAppOutput>().ShouldHaveSingleItem();
        appOut.Untrusted.ShouldBeTrue();
        appOut.ClipboardWrite.ShouldBeFalse();
        appOut.ArtifactId.ShouldNotBeNull();
    }
}
