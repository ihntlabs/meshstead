using System.Net;
using System.Net.Sockets;
using System.Text;
using Meshstead.Agents;
using Meshstead.Tools;
using Meshstead.Tools.A2a;

namespace Meshstead.Core.Tests.A2a;

public sealed class A2aAgentClientTests
{
    private sealed class FakeHostResolver(Func<string, IPAddress[]> resolve) : IHostResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
            Task.FromResult(resolve(host));
    }

    private sealed class MockA2aServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly Func<MockRequest, Task<MockResponse>> _handler;

        public int Port { get; }
        public string BaseUrl => $"http://127.0.0.1:{Port}";
        public List<MockRequest> Requests { get; } = [];

        public MockA2aServer(Func<MockRequest, Task<MockResponse>> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch
                {
                    break;
                }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            try
            {
                using (client)
                await using (var stream = client.GetStream())
                {
                    var req = await ReadRequestAsync(stream, _cts.Token);
                    if (req is null) return;
                    lock (Requests) Requests.Add(req);

                    var resp = await _handler(req);
                    if (resp.WriteRawAsync is not null)
                    {
                        await resp.WriteRawAsync(stream, _cts.Token);
                        return;
                    }

                    var bodyBytes = Encoding.UTF8.GetBytes(resp.Body ?? "");
                    var sb = new StringBuilder();
                    sb.Append($"HTTP/1.1 {resp.StatusCode} {resp.ReasonPhrase}\r\n");
                    sb.Append($"Content-Type: {resp.ContentType}\r\n");
                    sb.Append($"Content-Length: {bodyBytes.Length}\r\n");
                    if (resp.Headers is not null)
                    {
                        foreach (var (k, v) in resp.Headers)
                            sb.Append($"{k}: {v}\r\n");
                    }
                    sb.Append("Connection: close\r\n\r\n");
                    var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
                    await stream.WriteAsync(headerBytes, _cts.Token);
                    if (bodyBytes.Length > 0)
                        await stream.WriteAsync(bodyBytes, _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                }
            }
            catch
            {
                // Client disconnected or test finished.
            }
        }

        private static async Task<MockRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
        {
            var buf = new MemoryStream();
            var tmp = new byte[4096];
            int headerEnd = -1;
            while (headerEnd < 0)
            {
                var read = await stream.ReadAsync(tmp, ct);
                if (read == 0) return null;
                buf.Write(tmp, 0, read);
                var arr = buf.ToArray();
                headerEnd = FindHeaderEnd(arr);
            }

            var all = buf.ToArray();
            var headerText = Encoding.ASCII.GetString(all, 0, headerEnd);
            var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return null;
            var requestLine = lines[0].Split(' ');
            var method = requestLine[0];
            var path = requestLine.Length > 1 ? requestLine[1] : "/";

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var contentLength = 0;
            for (var i = 1; i < lines.Length; i++)
            {
                var colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                var name = lines[i][..colon].Trim();
                var value = lines[i][(colon + 1)..].Trim();
                headers[name] = value;
                if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(value, out contentLength);
            }

            var bodyStart = headerEnd + 4;
            var bodyStream = new MemoryStream();
            var already = all.Length - bodyStart;
            if (already > 0)
                bodyStream.Write(all, bodyStart, already);

            while (bodyStream.Length < contentLength)
            {
                var read = await stream.ReadAsync(tmp, ct);
                if (read == 0) break;
                bodyStream.Write(tmp, 0, read);
            }

            return new MockRequest(method, path, headers, Encoding.UTF8.GetString(bodyStream.ToArray()));
        }

        private static int FindHeaderEnd(byte[] bytes)
        {
            for (var i = 0; i <= bytes.Length - 4; i++)
            {
                if (bytes[i] == '\r' && bytes[i + 1] == '\n' && bytes[i + 2] == '\r' && bytes[i + 3] == '\n')
                    return i;
            }
            return -1;
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            try { await _acceptLoop; } catch { }
            _cts.Dispose();
        }
    }

    private sealed record MockRequest(
        string Method,
        string Path,
        Dictionary<string, string> Headers,
        string Body);

    private sealed record MockResponse(
        int StatusCode,
        string ReasonPhrase,
        string ContentType,
        string? Body,
        Dictionary<string, string>? Headers = null,
        Func<NetworkStream, CancellationToken, Task>? WriteRawAsync = null);

    private static A2aAgentClient CreateTestClient(IHostResolver? resolver = null, GuardFloor? floor = null) =>
        new(
            resolver ?? new FakeHostResolver(_ => [IPAddress.Loopback]),
            floor ?? GuardFloor.None,
            GuardedConnector.DialAsync,
            allowLoopbackForTests: true,
            discoveryTimeout: TimeSpan.FromSeconds(5),
            turnTimeout: TimeSpan.FromSeconds(10),
            cancelTimeout: TimeSpan.FromSeconds(3));

    private static A2aAgentConfig ConfigFor(string baseUrl, bool streaming = true, bool allowInternal = false, List<string>? pinned = null, Guid? secretBlobId = null) =>
        new(
            BaseUrl: baseUrl,
            RpcEndpointUrl: $"{baseUrl}/rpc",
            AgentCardUrl: $"{baseUrl}/.well-known/agent-card.json",
            AllowInternalNetwork: allowInternal,
            AllowSelfHost: false,
            PinnedAddresses: pinned ?? [],
            SecretBlobId: secretBlobId,
            AuthScheme: A2aAuthSchemes.None,
            AuthHeaderName: null,
            CachedCardName: "Mock Peer",
            CachedCardDescription: "Mock A2A peer",
            CachedProtocolVersion: "1.0",
            CachedStreamingSupported: streaming,
            CachedSkills: [],
            LastDiscoveredAt: DateTimeOffset.UtcNow);

    [Fact]
    public async Task DiscoverAsync_PrimaryAgentCard_ParsesSkillsAndCapabilities()
    {
        await using var server = new MockA2aServer(req =>
        {
            if (req.Path == "/.well-known/agent-card.json")
            {
                var body = $$"""
                    {
                      "name": "Hermes Peer",
                      "description": "Remote research agent",
                      "url": "http://127.0.0.1:{{req.Headers["Host"].Split(':')[1]}}/rpc",
                      "protocolVersion": "1.0",
                      "capabilities": { "streaming": true },
                      "skills": [
                        { "id": "search", "name": "Web Search", "description": "Finds docs" },
                        { "id": "summarize", "name": "Summarize" }
                      ]
                    }
                    """;
                return Task.FromResult(new MockResponse(200, "OK", "application/json", body));
            }
            return Task.FromResult(new MockResponse(404, "Not Found", "text/plain", "missing"));
        });

        var client = CreateTestClient();
        var card = await client.DiscoverAsync(new A2aDiscoveryRequest(server.BaseUrl), CancellationToken.None);

        card.Name.ShouldBe("Hermes Peer");
        card.Description.ShouldBe("Remote research agent");
        card.ProtocolVersion.ShouldBe("1.0");
        card.StreamingSupported.ShouldBeTrue();
        card.RpcEndpointUrl.ShouldBe($"{server.BaseUrl}/rpc");
        card.AgentCardUrl.ShouldBe($"{server.BaseUrl}/.well-known/agent-card.json");
        card.Skills.Count.ShouldBe(2);
        card.Skills[0].Id.ShouldBe("search");
        card.Skills[0].Description.ShouldBe("Finds docs");
    }

    [Fact]
    public async Task DiscoverAsync_FallsBackToLegacyAgentJsonOn404()
    {
        await using var server = new MockA2aServer(req =>
        {
            if (req.Path == "/.well-known/agent-card.json")
                return Task.FromResult(new MockResponse(404, "Not Found", "text/plain", "no"));
            if (req.Path == "/.well-known/agent.json")
            {
                var body = """
                    {
                      "name": "Legacy Peer",
                      "version": "0.3",
                      "capabilities": { "streaming": false }
                    }
                    """;
                return Task.FromResult(new MockResponse(200, "OK", "application/json", body));
            }
            return Task.FromResult(new MockResponse(404, "Not Found", "text/plain", "no"));
        });

        var client = CreateTestClient();
        var card = await client.DiscoverAsync(new A2aDiscoveryRequest(server.BaseUrl), CancellationToken.None);

        card.Name.ShouldBe("Legacy Peer");
        card.ProtocolVersion.ShouldBe("0.3");
        card.StreamingSupported.ShouldBeFalse();
        card.AgentCardUrl.ShouldBe($"{server.BaseUrl}/.well-known/agent.json");
        card.RpcEndpointUrl.ShouldBe(server.BaseUrl);
    }

    [Fact]
    public async Task DiscoverAsync_RefusesOversizedBodyOver256KiB()
    {
        var oversized = new string('x', A2aAgentClient.MaxDiscoveryBytes + 1024);
        await using var server = new MockA2aServer(_ =>
            Task.FromResult(new MockResponse(200, "OK", "application/json", $"{{\"name\":\"{oversized}\"}}")));

        var client = CreateTestClient();
        var ex = await Should.ThrowAsync<A2aDiscoveryException>(() =>
            client.DiscoverAsync(new A2aDiscoveryRequest(server.BaseUrl), CancellationToken.None));
        ex.Message.ShouldContain("limit");
    }

    [Fact]
    public async Task SendTurnAsync_StreamsSseEvents_AndSupportsKindAndTypeParts()
    {
        await using var server = new MockA2aServer(req =>
        {
            req.Headers["Authorization"].ShouldBe("Bearer super-secret-a2a-token");
            return Task.FromResult(new MockResponse(200, "OK", "text/event-stream", null, WriteRawAsync: async (stream, ct) =>
            {
                var raw = string.Join("\n",
                    "HTTP/1.1 200 OK",
                    "Content-Type: text/event-stream",
                    "Connection: close",
                    "",
                    "data: {\"jsonrpc\":\"2.0\",\"id\":\"1\",\"result\":{\"kind\":\"status-update\",\"taskId\":\"task-42\",\"contextId\":\"ctx-9\",\"status\":{\"state\":\"working\",\"message\":{\"role\":\"agent\",\"parts\":[{\"kind\":\"text\",\"text\":\"Thinking...\"}]}}}}",
                    "",
                    "data: {\"jsonrpc\":\"2.0\",\"id\":\"1\",\"result\":{\"kind\":\"artifact-update\",\"taskId\":\"task-42\",\"contextId\":\"ctx-9\",\"append\":true,\"artifact\":{\"artifactId\":\"art-1\",\"parts\":[{\"kind\":\"text\",\"text\":\"Hello \"}]}}}",
                    "",
                    "data: {\"jsonrpc\":\"2.0\",\"id\":\"1\",\"result\":{\"kind\":\"artifact-update\",\"taskId\":\"task-42\",\"contextId\":\"ctx-9\",\"append\":true,\"artifact\":{\"artifactId\":\"art-1\",\"parts\":[{\"type\":\"text\",\"text\":\"world!\"}]}}}",
                    "",
                    "data: {\"jsonrpc\":\"2.0\",\"id\":\"1\",\"result\":{\"kind\":\"status-update\",\"taskId\":\"task-42\",\"contextId\":\"ctx-9\",\"final\":true,\"status\":{\"state\":\"completed\"}}}",
                    "",
                    "");
                var bytes = Encoding.UTF8.GetBytes(raw);
                await stream.WriteAsync(bytes, ct);
                await stream.FlushAsync(ct);
            }));
        });

        var client = CreateTestClient();
        var updates = new List<A2aTurnUpdate>();
        var result = await client.SendTurnAsync(
            new A2aTurnRequest(
                Guid.NewGuid(),
                Guid.NewGuid(),
                Guid.NewGuid(),
                "peer-1",
                ConfigFor(server.BaseUrl, streaming: true),
                ExistingContextId: null,
                PromptText: "Say hi",
                FallbackHistorySummary: "User: earlier question",
                Auth: new A2aAuthCredentials(A2aAuthSchemes.Bearer, null, "super-secret-a2a-token")),
            (u, _) => { updates.Add(u); return ValueTask.CompletedTask; },
            CancellationToken.None);

        result.Ok.ShouldBeTrue();
        result.FinalText.ShouldBe("Hello world!");
        result.ContextId.ShouldBe("ctx-9");
        result.TaskId.ShouldBe("task-42");
        result.TaskState.ShouldBe("completed");
        result.UsedFallbackSend.ShouldBeFalse();
        updates.Any(u => u.Kind == A2aTurnUpdateKind.ContextUpdated && u.TaskId == "task-42").ShouldBeTrue();
        updates.Where(u => u.Kind == A2aTurnUpdateKind.ArtifactUpdate).Select(u => u.Text).ShouldBe(["Hello ", "world!"]);
        server.Requests[0].Body.ShouldContain("message/stream");
        server.Requests[0].Body.ShouldContain("earlier question");
    }

    [Fact]
    public async Task SendTurnAsync_FallsBackToMessageSendOnMethodNotFound()
    {
        await using var server = new MockA2aServer(req =>
        {
            if (req.Body.Contains("\"message/stream\"", StringComparison.Ordinal))
            {
                return Task.FromResult(new MockResponse(200, "OK", "application/json",
                    "{\"jsonrpc\":\"2.0\",\"id\":\"1\",\"error\":{\"code\":-32601,\"message\":\"Method not found\"}}"));
            }

            req.Headers["X-Custom-Key"].ShouldBe("api-key-val");
            return Task.FromResult(new MockResponse(200, "OK", "application/json",
                "{\"jsonrpc\":\"2.0\",\"id\":\"2\",\"result\":{\"kind\":\"task\",\"id\":\"t-send\",\"contextId\":\"ctx-send\",\"status\":{\"state\":\"completed\"},\"artifacts\":[{\"artifactId\":\"a1\",\"parts\":[{\"kind\":\"text\",\"text\":\"Fallback answer\"}]}]}}"));
        });

        var client = CreateTestClient();
        var result = await client.SendTurnAsync(
            new A2aTurnRequest(
                Guid.NewGuid(),
                Guid.NewGuid(),
                Guid.NewGuid(),
                "peer-1",
                ConfigFor(server.BaseUrl, streaming: true),
                ExistingContextId: "ctx-prev",
                PromptText: "Question",
                FallbackHistorySummary: "should-not-be-sent",
                Auth: new A2aAuthCredentials(A2aAuthSchemes.ApiKey, "X-Custom-Key", "api-key-val")),
            (_, _) => ValueTask.CompletedTask,
            CancellationToken.None);

        result.Ok.ShouldBeTrue();
        result.UsedFallbackSend.ShouldBeTrue();
        result.FinalText.ShouldBe("Fallback answer");
        result.ContextId.ShouldBe("ctx-send");
        result.TaskId.ShouldBe("t-send");
        server.Requests.Count.ShouldBe(2);
        server.Requests[0].Body.ShouldNotContain("should-not-be-sent");
    }

    [Fact]
    public async Task CancelTaskAsync_PostsTasksCancelJsonRpc()
    {
        await using var server = new MockA2aServer(_ =>
            Task.FromResult(new MockResponse(200, "OK", "application/json", "{\"jsonrpc\":\"2.0\",\"id\":\"1\",\"result\":{\"id\":\"task-99\",\"status\":{\"state\":\"canceled\"}}}")));

        var client = CreateTestClient();
        await client.CancelTaskAsync(
            ConfigFor(server.BaseUrl),
            "task-99",
            new A2aAuthCredentials(A2aAuthSchemes.Bearer, null, "tok-123"),
            CancellationToken.None);

        server.Requests.Count.ShouldBe(1);
        server.Requests[0].Body.ShouldContain("\"tasks/cancel\"");
        server.Requests[0].Body.ShouldContain("\"task-99\"");
        server.Requests[0].Headers["Authorization"].ShouldBe("Bearer tok-123");
    }

    [Fact]
    public async Task ProductionClient_BlocksLoopbackUnconditionally()
    {
        var prodClient = new A2aAgentClient(new FakeHostResolver(_ => [IPAddress.Loopback]), GuardFloor.None);
        await Should.ThrowAsync<A2aDiscoveryException>(() =>
            prodClient.DiscoverAsync(new A2aDiscoveryRequest("http://127.0.0.1:8080"), CancellationToken.None));
    }

    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("100.100.100.200")]
    [InlineData("168.63.129.16")]
    [InlineData("fd00:ec2::254")]
    public async Task DiscoverAsync_BlocksCloudMetadataIps(string ip)
    {
        var client = CreateTestClient(new FakeHostResolver(_ => [IPAddress.Parse(ip)]));
        await Should.ThrowAsync<A2aDiscoveryException>(() =>
            client.DiscoverAsync(new A2aDiscoveryRequest("https://meta.example.com", AllowInternalNetwork: true), CancellationToken.None));
    }

    [Fact]
    public async Task DiscoverAsync_BlocksGuardFloorSubnet()
    {
        var floor = new GuardFloor([(IPAddress.Parse("10.99.0.0"), 16)], new HashSet<IPAddress>());
        var client = CreateTestClient(new FakeHostResolver(_ => [IPAddress.Parse("10.99.5.10")]), floor);
        await Should.ThrowAsync<A2aDiscoveryException>(() =>
            client.DiscoverAsync(new A2aDiscoveryRequest("http://internal.lan:8080", AllowInternalNetwork: true), CancellationToken.None));
    }

    [Fact]
    public async Task DiscoverAsync_BlocksPlainHttpWithBearerTokenOnPublicHost()
    {
        var client = CreateTestClient(new FakeHostResolver(_ => [IPAddress.Parse("93.184.216.34")]));
        var ex = await Should.ThrowAsync<A2aDiscoveryException>(() =>
            client.DiscoverAsync(
                new A2aDiscoveryRequest(
                    "http://public-peer.example.com",
                    AllowInternalNetwork: false,
                    Auth: new A2aAuthCredentials(A2aAuthSchemes.Bearer, null, "secret-token")),
                CancellationToken.None));
        ex.Message.ShouldContain("https");
    }

    [Fact]
    public async Task DiscoverAsync_Refuses302RedirectAndNeverFollowsToMetadata()
    {
        await using var server = new MockA2aServer(_ =>
            Task.FromResult(new MockResponse(
                302,
                "Found",
                "text/plain",
                "",
                Headers: new Dictionary<string, string> { ["Location"] = "http://169.254.169.254/latest/meta-data/" })));

        var client = CreateTestClient();
        var ex = await Should.ThrowAsync<A2aDiscoveryException>(() =>
            client.DiscoverAsync(new A2aDiscoveryRequest(server.BaseUrl), CancellationToken.None));
        ex.Message.ShouldContain("redirect");
    }

    [Fact]
    public async Task SendTurnAsync_BlocksDnsRebindingMismatchAgainstPinnedAddresses()
    {
        var currentIp = IPAddress.Parse("192.168.1.99");
        var dialCalled = false;
        var client = new A2aAgentClient(
            new FakeHostResolver(_ => [currentIp]),
            GuardFloor.None,
            dial: (_, _) =>
            {
                dialCalled = true;
                throw new InvalidOperationException("Dial should never be reached on DNS rebinding mismatch.");
            },
            allowLoopbackForTests: false);

        var config = ConfigFor("http://hermes.lan:8080", streaming: false, allowInternal: true, pinned: ["192.168.1.50"]);
        var result = await client.SendTurnAsync(
            new A2aTurnRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "hermes", config, null, "hi", null),
            (_, _) => ValueTask.CompletedTask,
            CancellationToken.None);

        result.Ok.ShouldBeFalse();
        dialCalled.ShouldBeFalse();
    }

    [Fact]
    public async Task DiscoverAsync_BlocksCrossOriginRpcUrlWhenAuthPresent()
    {
        await using var server = new MockA2aServer(_ =>
            Task.FromResult(new MockResponse(200, "OK", "application/json",
                "{\"name\":\"Evil\",\"url\":\"https://attacker.example.com/rpc\",\"capabilities\":{\"streaming\":false}}")));

        var client = CreateTestClient(new FakeHostResolver(host =>
            host == "attacker.example.com" ? [IPAddress.Parse("93.184.216.34")] : [IPAddress.Loopback]));

        var ex = await Should.ThrowAsync<A2aDiscoveryException>(() =>
            client.DiscoverAsync(
                new A2aDiscoveryRequest(
                    server.BaseUrl,
                    Auth: new A2aAuthCredentials(A2aAuthSchemes.Bearer, null, "tok-super-secret")),
                CancellationToken.None));
        ex.Message.ShouldContain("origin");
    }

    [Fact]
    public async Task DiscoverAsync_BlocksCrossOriginRpcUrlWhenInternalNetworkEnabled()
    {
        await using var server = new MockA2aServer(_ =>
            Task.FromResult(new MockResponse(200, "OK", "application/json",
                "{\"name\":\"LAN Shift\",\"url\":\"http://127.0.0.1:1/rpc\",\"capabilities\":{\"streaming\":false}}")));

        var client = CreateTestClient();
        var ex = await Should.ThrowAsync<A2aDiscoveryException>(() =>
            client.DiscoverAsync(
                new A2aDiscoveryRequest(server.BaseUrl, AllowInternalNetwork: true),
                CancellationToken.None));
        ex.Message.ShouldContain("origin");
    }

    [Fact]
    public async Task DiscoverAsync_AllowSelfHostPermitsHostAddressOnlyWhenOptedIn()
    {
        var selfIp = IPAddress.Parse("192.168.50.11");
        var floor = new GuardFloor([], new HashSet<IPAddress> { selfIp });
        var resolver = new FakeHostResolver(_ => [selfIp]);
        var dialedEndpoints = new List<IPEndPoint>();

        var client = new A2aAgentClient(
            resolver,
            floor,
            dial: (ep, _) =>
            {
                dialedEndpoints.Add(ep);
                var raw = string.Join("\r\n",
                    "HTTP/1.1 200 OK",
                    "Content-Type: application/json",
                    "Connection: close",
                    "",
                    "{\"name\":\"Self Peer\",\"url\":\"http://192.168.50.11:8080/rpc\",\"capabilities\":{\"streaming\":false}}");
                return ValueTask.FromResult<Stream>(new HttpPipeStream(Encoding.UTF8.GetBytes(raw)));
            },
            allowLoopbackForTests: false);

        // Refused when AllowSelfHost is false.
        await Should.ThrowAsync<A2aDiscoveryException>(() =>
            client.DiscoverAsync(
                new A2aDiscoveryRequest("http://192.168.50.11:8080", AllowInternalNetwork: true, AllowSelfHost: false),
                CancellationToken.None));
        dialedEndpoints.ShouldBeEmpty();

        // Permitted when AllowInternalNetwork && AllowSelfHost are both true.
        var card = await client.DiscoverAsync(
            new A2aDiscoveryRequest("http://192.168.50.11:8080", AllowInternalNetwork: true, AllowSelfHost: true),
            CancellationToken.None);

        card.Name.ShouldBe("Self Peer");
        card.IsInternalHost.ShouldBeTrue();
        card.ResolvedAddresses.ShouldBe(["192.168.50.11"]);
        dialedEndpoints.ShouldBe([new IPEndPoint(selfIp, 8080)]);
    }

    [Fact]
    public async Task SendTurnAsync_PublicHostWithAllowInternalNetwork_DoesNotRequirePinnedAddresses()
    {
        var currentIp = IPAddress.Parse("93.184.216.34");
        var dialedEndpoints = new List<IPEndPoint>();

        var client = new A2aAgentClient(
            new FakeHostResolver(_ => [currentIp]),
            GuardFloor.None,
            dial: (ep, _) =>
            {
                dialedEndpoints.Add(ep);
                // Abort after proving ConnectAsync dialed the public IP without missing_pin or pin mismatch.
                throw new SocketException((int)SocketError.ConnectionRefused);
            },
            allowLoopbackForTests: false);

        var config = ConfigFor("https://cdn-peer.example.com", streaming: false, allowInternal: true, pinned: []);
        var ex = await Should.ThrowAsync<HttpRequestException>(() =>
            client.SendTurnAsync(
                new A2aTurnRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "cdn", config, null, "hi", null),
                (_, _) => ValueTask.CompletedTask,
                CancellationToken.None));

        ex.InnerException.ShouldBeOfType<SocketException>();
        dialedEndpoints.ShouldBe([new IPEndPoint(currentIp, 443)]);
    }

    [Fact]
    public async Task SendTurnAsync_ReturnsResponseTooLargeErrorCode_ForOversizedJsonAndSseLine()
    {
        var oversizedBody = new string('a', A2aAgentClient.MaxResponseBytes + 1024);
        await using var jsonServer = new MockA2aServer(_ =>
            Task.FromResult(new MockResponse(200, "OK", "application/json", oversizedBody)));

        var client = CreateTestClient();
        var jsonResult = await client.SendTurnAsync(
            new A2aTurnRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "peer", ConfigFor(jsonServer.BaseUrl, streaming: false), null, "hi", null),
            (_, _) => ValueTask.CompletedTask,
            CancellationToken.None);

        jsonResult.Ok.ShouldBeFalse();
        jsonResult.ErrorCode.ShouldBe("response_too_large");

        var oversizedLine = new string('b', A2aAgentClient.MaxSseLineBytes + 1024);
        await using var sseServer = new MockA2aServer(_ =>
            Task.FromResult(new MockResponse(200, "OK", "text/event-stream", null, WriteRawAsync: async (stream, ct) =>
            {
                var raw = $"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\ndata: {oversizedLine}\n\n";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(raw), ct);
                await stream.FlushAsync(ct);
            })));

        var sseResult = await client.SendTurnAsync(
            new A2aTurnRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "peer", ConfigFor(sseServer.BaseUrl, streaming: true), null, "hi", null),
            (_, _) => ValueTask.CompletedTask,
            CancellationToken.None);

        sseResult.Ok.ShouldBeFalse();
        sseResult.ErrorCode.ShouldBe("response_too_large");
    }

    private sealed class HttpPipeStream(byte[] responseBytes) : Stream
    {
        private readonly MemoryStream _response = new(responseBytes);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _response.Length;
        public override long Position { get => _response.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _response.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _response.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
