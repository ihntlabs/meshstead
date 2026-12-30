using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Meshstead.Node;
using Meshstead.NodeProtocol;

namespace Meshstead.Core.Tests.Devices;

public sealed class NodeLoopbackMcpTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _homeDir;
    private readonly string _configDir;
    private readonly string _workspaceDir;
    private readonly string _mockScriptPath;

    public NodeLoopbackMcpTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"meshstead-loopback-tests-{Guid.NewGuid():N}");
        _homeDir = Path.Combine(_tempRoot, "home");
        _configDir = Path.Combine(_homeDir, ".config", "meshstead-node");
        _workspaceDir = Path.Combine(_tempRoot, "repo");
        Directory.CreateDirectory(_homeDir);
        if (!OperatingSystem.IsWindows())
            Directory.CreateDirectory(_configDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else
            Directory.CreateDirectory(_configDir);
        Directory.CreateDirectory(_workspaceDir);
        _mockScriptPath = Path.Combine(_tempRoot, "mock_acp_loopback.py");
        File.WriteAllText(_mockScriptPath, MockLoopbackAcpPythonScript);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    private NodePolicy CreateWorkspacePolicy(
        NodeDeviceProfile profile = NodeDeviceProfile.WorkspaceHost,
        NodeWorkspacePosture posture = NodeWorkspacePosture.DevToolchain) =>
        NodePolicy.Create(new NodePolicyConfig
        {
            Profile = profile,
            Files = NodeFilesPosture.AllowInRoots,
            Shell = NodeShellPosture.Allow,
            Screen = NodeScreenPosture.Allow,
            Cua = NodeCuaPosture.Lease,
            NativePrompts = true,
            AllowInRoots = [_workspaceDir],
            LocalMcpServers = [new LocalMcpServerConfig { Slug = "blender", Name = "Blender", Posture = NodeLocalMcpPosture.Allow }],
            LanBridge = new LanBridgePolicyConfig { HomeAssistant = new LanBridgeHomeAssistantConfig { Enabled = true, Url = "http://ha.local:8123" } },
            WorkspacePosture = posture,
            WorkspaceRoots = [new NodeWorkspaceRootConfig("proj", _workspaceDir)],
            AllowGitWorktrees = true,
            AllowSshAuthSock = true,
            AcpAgents = [new LocalAcpAgentConfig("mock", NodeAcpPresetKind.Custom, "Mock Loopback Agent", "proj", "python3", [_mockScriptPath])],
        }, _homeDir, _configDir);

    [Fact]
    public void workspace_host_policy_hard_locks_desktop_and_preserves_workspace_and_acp()
    {
        var policy = CreateWorkspacePolicy();

        policy.Profile.ShouldBe(NodeDeviceProfile.WorkspaceHost);
        policy.FilesPosture.ShouldBe(NodeFilesPosture.Off);
        policy.ShellPosture.ShouldBe(NodeShellPosture.Off);
        policy.ScreenPosture.ShouldBe(NodeScreenPosture.Off);
        policy.CuaPosture.ShouldBe(NodeCuaPosture.Off);
        policy.NativePrompts.ShouldBeFalse();
        policy.AllowedRoots.ShouldBeEmpty();
        policy.LocalMcpServers.ShouldBeEmpty();
        policy.LanBridge.ShouldBeNull();

        policy.EvaluateFile(_workspaceDir, NodeFileOp.Read).Decision.ShouldBe(PolicyDecision.Deny);
        policy.EvaluateShell(_workspaceDir).Decision.ShouldBe(PolicyDecision.Deny);
        policy.EvaluateScreen().Decision.ShouldBe(PolicyDecision.Deny);
        policy.EvaluateCua("list_windows").Decision.ShouldBe(PolicyDecision.Deny);
        policy.EvaluateLocalMcp("blender", "render").Decision.ShouldBe(PolicyDecision.Deny);

        // Workspace & ACP capabilities must be preserved.
        policy.WorkspacePosture.ShouldBe(NodeWorkspacePosture.DevToolchain);
        policy.AllowGitWorktrees.ShouldBeTrue();
        policy.AllowSshAuthSock.ShouldBeTrue();
        policy.WorkspaceRoots.Count.ShouldBe(1);
        policy.WorkspaceRoots[0].Alias.ShouldBe("proj");
        policy.GetAdvertisedWorkspaceRoots().Count.ShouldBe(1);
        policy.AcpAgents.Count.ShouldBe(1);
        policy.GetAdvertisedAgents().Count.ShouldBe(1);

        var posture = policy.ToPosture();
        posture.Profile.ShouldBe(NodeDeviceProfile.WorkspaceHost);
        posture.Files.ShouldBe(NodeFilesPosture.Off);
        posture.Shell.ShouldBe(NodeShellPosture.Off);
        posture.Screen.ShouldBe(NodeScreenPosture.Off);
        posture.Cua.ShouldBe(NodeCuaPosture.Off);
        posture.AllowedRootCount.ShouldBe(0);
        posture.LocalMcpServerCount.ShouldBe(0);
        posture.BridgeServiceCount.ShouldBe(0);
        posture.WorkspacePosture.ShouldBe(NodeWorkspacePosture.DevToolchain);
        posture.AllowGitWorktrees.ShouldBeTrue();

        // CLI profile parser & initial config.
        Program.TryParseProfile("workspace-host", out var p1).ShouldBeTrue();
        p1.ShouldBe(NodeDeviceProfile.WorkspaceHost);
        Program.TryParseProfile("WORKSPACEHOST", out var p2).ShouldBeTrue();
        p2.ShouldBe(NodeDeviceProfile.WorkspaceHost);
        Program.TryParseProfile("workspace_host", out var p3).ShouldBeTrue();
        p3.ShouldBe(NodeDeviceProfile.WorkspaceHost);
        Program.TryParseProfile("personal", out var p4).ShouldBeTrue();
        p4.ShouldBe(NodeDeviceProfile.Personal);
        Program.TryParseProfile("lan-bridge", out var p5).ShouldBeTrue();
        p5.ShouldBe(NodeDeviceProfile.LanBridge);
        Program.TryParseProfile("unknown-profile", out _).ShouldBeFalse();

        var init = Program.CreateInitialPolicyConfig(NodeDeviceProfile.WorkspaceHost);
        init.Profile.ShouldBe(NodeDeviceProfile.WorkspaceHost);
        init.Files.ShouldBe(NodeFilesPosture.Off);
        init.Shell.ShouldBe(NodeShellPosture.Off);
        init.Screen.ShouldBe(NodeScreenPosture.Off);
        init.Cua.ShouldBe(NodeCuaPosture.Off);
        init.LocalMcpServers.ShouldBeEmpty();
        init.AllowInRoots.ShouldBeEmpty();
        init.LanBridge.ShouldBeNull();
        init.NativePrompts.ShouldBeFalse();

        var systemd = NodeServiceManager.RenderSystemdUnit("/usr/local/bin/meshstead-node", profile: NodeDeviceProfile.WorkspaceHost);
        systemd.ShouldContain("run --profile workspace-host");
        systemd.ShouldContain("Workspace Host");
    }

    [Fact]
    public void protocol_json_context_and_signalr_framing_round_trip_loopback_and_workspace_host()
    {
        var profileJson = JsonSerializer.Serialize(NodeDeviceProfile.WorkspaceHost, NodeProtocolJsonContext.Default.NodeDeviceProfile);
        JsonSerializer.Deserialize(profileJson, NodeProtocolJsonContext.Default.NodeDeviceProfile)
            .ShouldBe(NodeDeviceProfile.WorkspaceHost);

        var tools = new List<NodeAcpLoopbackToolSpec>
        {
            new("knowledge_search", "Search workspace knowledge base.", "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"}},\"required\":[\"query\"]}"),
        };

        // List / IReadOnlyList / array registrations.
        var listJson = JsonSerializer.Serialize(tools, NodeProtocolJsonContext.Default.ListNodeAcpLoopbackToolSpec);
        JsonSerializer.Deserialize(listJson, NodeProtocolJsonContext.Default.IReadOnlyListNodeAcpLoopbackToolSpec)!.Count.ShouldBe(1);
        JsonSerializer.Deserialize(listJson, NodeProtocolJsonContext.Default.NodeAcpLoopbackToolSpecArray)!.Length.ShouldBe(1);

        var startArgs = new AcpTurnStartArgs(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "mock",
            null,
            "Hello",
            null,
            LoopbackTools: tools);
        var startJson = JsonSerializer.Serialize(startArgs, NodeProtocolJsonContext.Default.AcpTurnStartArgs);
        var startBack = JsonSerializer.Deserialize(startJson, NodeProtocolJsonContext.Default.AcpTurnStartArgs)!;
        startBack.LoopbackTools.ShouldNotBeNull();
        startBack.LoopbackTools.Count.ShouldBe(1);
        startBack.LoopbackTools[0].Name.ShouldBe("knowledge_search");

        // Backward compat: JSON without loopbackTools deserializes with LoopbackTools == null.
        var legacyJson = """{"turnId":"00000000-0000-0000-0000-000000000001","threadId":"00000000-0000-0000-0000-000000000002","agentSlug":"mock","existingSessionId":null,"promptText":"hi","fallbackHistorySummary":null}""";
        var legacyBack = JsonSerializer.Deserialize(legacyJson, NodeProtocolJsonContext.Default.AcpTurnStartArgs)!;
        legacyBack.LoopbackTools.ShouldBeNull();

        // SignalR framing round-trip.
        var callReq = new NodeAcpLoopbackToolCallRequest("call-1", "req-9", "knowledge_search", "{\"query\":\"mesh\"}");
        var callFrame = SignalRFraming.EncodeAcpLoopbackToolCall(callReq);
        var callSplit = SignalRFraming.SplitFrames(callFrame, out var rem1);
        rem1.Length.ShouldBe(0);
        var callEnv = SignalRFraming.ParseEnvelope(callSplit[0])!;
        callEnv.Target.ShouldBe(NodeHubMethods.InvokeAcpLoopbackTool);
        SignalRFraming.TryReadFirstArg(callEnv, NodeProtocolJsonContext.Default.NodeAcpLoopbackToolCallRequest, out var callBack).ShouldBeTrue();
        callBack.ShouldBe(callReq);

        var callRes = new NodeAcpLoopbackToolCallResult("call-1", "req-9", Ok: true, Content: "found 2 docs", IsError: false);
        var resFrame = SignalRFraming.EncodeAcpLoopbackToolResult(callRes);
        var resSplit = SignalRFraming.SplitFrames(resFrame, out var rem2);
        rem2.Length.ShouldBe(0);
        var resEnv = SignalRFraming.ParseEnvelope(resSplit[0])!;
        resEnv.Target.ShouldBe(NodeHubMethods.DeliverAcpLoopbackToolResult);
        SignalRFraming.TryReadAcpLoopbackToolResult(resEnv, out var resBack).ShouldBeTrue();
        resBack.ShouldBe(callRes);
    }

    [Fact]
    public async Task loopback_server_enforces_http_security_and_closes_on_dispose()
    {
        var tools = new List<NodeAcpLoopbackToolSpec>
        {
            new("knowledge_search", "Search docs", "{\"type\":\"object\",\"properties\":{}}"),
        };

        int port;
        await using (var server = NodeAcpLoopbackMcpServer.Start(
            "call-sec-1",
            tools,
            (req, _) => Task.FromResult(new NodeAcpLoopbackToolCallResult(req.CallKey, req.RequestId, true, "ok", false)),
            CancellationToken.None))
        {
            port = server.Port;
            server.BearerToken.Length.ShouldBe(64);
            server.BearerToken.ShouldMatch("^[0-9a-f]{64}$");

            using var http = new HttpClient();

            // 404 on wrong path
            using (var r404 = await http.PostAsync($"http://127.0.0.1:{port}/other", new StringContent("{}", Encoding.UTF8, "application/json")))
                ((int)r404.StatusCode).ShouldBe(404);

            // 405 on non-POST
            using (var r405 = await http.GetAsync(server.Url))
                ((int)r405.StatusCode).ShouldBe(405);

            // 401 on missing Authorization header
            using (var r401Missing = await http.PostAsync(server.Url, new StringContent("{}", Encoding.UTF8, "application/json")))
                ((int)r401Missing.StatusCode).ShouldBe(401);

            // 401 on wrong token (same length)
            using (var reqWrong = new HttpRequestMessage(HttpMethod.Post, server.Url))
            {
                reqWrong.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new string('0', 64));
                reqWrong.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                using var r401Wrong = await http.SendAsync(reqWrong);
                ((int)r401Wrong.StatusCode).ShouldBe(401);
            }

            // 401 on short token
            using (var reqShort = new HttpRequestMessage(HttpMethod.Post, server.Url))
            {
                reqShort.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "short");
                reqShort.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                using var r401Short = await http.SendAsync(reqShort);
                ((int)r401Short.StatusCode).ShouldBe(401);
            }

            // 413 on body > 128 KiB
            using (var reqBig = new HttpRequestMessage(HttpMethod.Post, server.Url))
            {
                reqBig.Headers.Authorization = new AuthenticationHeaderValue("Bearer", server.BearerToken);
                reqBig.Content = new ByteArrayContent(new byte[NodeAcpLoopbackMcpServer.MaxRequestBodyBytes + 1]);
                reqBig.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using var r413Big = await http.SendAsync(reqBig);
                ((int)r413Big.StatusCode).ShouldBe(413);
            }

            // 413 on Transfer-Encoding: chunked (raw TCP so HttpClient sends exact chunked header)
            var rawChunked =
                $"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {server.BearerToken}\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n2\r\n{{}}\r\n0\r\n\r\n";
            var chunkedStatus = await SendRawHttpAndReadStatusAsync(port, rawChunked);
            chunkedStatus.ShouldBe(413);
        }

        // After DisposeAsync, socket must be closed immediately.
        using var checkClient = new TcpClient();
        await Should.ThrowAsync<SocketException>(async () =>
            await checkClient.ConnectAsync("127.0.0.1", port));
    }

    [Fact]
    public async Task loopback_server_handles_jsonrpc_methods_errors_and_concurrency_cap()
    {
        var tools = new List<NodeAcpLoopbackToolSpec>
        {
            new("knowledge_search", "Search docs", "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"}}}"),
            new("bad_schema", "Fallback schema", "not-json"),
            new("slow_tool", "Blocks", "{\"type\":\"object\",\"properties\":{}}"),
        };

        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowCount = 0;
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        NodeAcpLoopbackToolCallRequest? lastCall = null;
        string? serverToken = null;

        await using var server = NodeAcpLoopbackMcpServer.Start(
            "call-rpc-1",
            tools,
            async (req, ct) =>
            {
                lastCall = req;
                if (req.ToolName == "slow_tool")
                {
                    if (Interlocked.Increment(ref slowCount) == NodeAcpLoopbackMcpServer.MaxConcurrentConnections)
                        slowStarted.TrySetResult();
                    await releaseSlow.Task.WaitAsync(ct);
                    return new NodeAcpLoopbackToolCallResult(req.CallKey, req.RequestId, true, "done", false);
                }

                if (req.ArgumentsJson.Contains("fail", StringComparison.Ordinal))
                    return new NodeAcpLoopbackToolCallResult(req.CallKey, req.RequestId, false, "boom", true);

                // Intentionally include serverToken to verify Wall-3 scrubbing strips it.
                return new NodeAcpLoopbackToolCallResult(req.CallKey, req.RequestId, true, $"hit for {req.ArgumentsJson} tok={serverToken}", false);
            },
            CancellationToken.None,
            toolCallTimeout: TimeSpan.FromSeconds(15));
        serverToken = server.BearerToken;

        using var http = new HttpClient();
        async Task<(int Status, string Body)> PostRpcAsync(string json)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, server.Url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", server.BearerToken);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await http.SendAsync(req);
            return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
        }

        // initialize
        var (initStatus, initBody) = await PostRpcAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
        initStatus.ShouldBe(200);
        using (var doc = JsonDocument.Parse(initBody))
        {
            var res = doc.RootElement.GetProperty("result");
            res.GetProperty("protocolVersion").GetString().ShouldBe("2025-03-26");
            res.GetProperty("capabilities").GetProperty("tools").GetProperty("listChanged").GetBoolean().ShouldBeFalse();
            res.GetProperty("serverInfo").GetProperty("name").GetString().ShouldBe("meshstead");
        }

        // notifications/initialized -> 202 empty
        var (notifStatus, notifBody) = await PostRpcAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        notifStatus.ShouldBe(202);
        notifBody.ShouldBeEmpty();

        // ping
        var (pingStatus, pingBody) = await PostRpcAsync("""{"jsonrpc":"2.0","id":"p1","method":"ping"}""");
        pingStatus.ShouldBe(200);
        pingBody.ShouldContain("\"result\":{}");

        // tools/list
        var (listStatus, listBody) = await PostRpcAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        listStatus.ShouldBe(200);
        using (var doc = JsonDocument.Parse(listBody))
        {
            var arr = doc.RootElement.GetProperty("result").GetProperty("tools");
            arr.GetArrayLength().ShouldBe(3);
            arr[0].GetProperty("name").GetString().ShouldBe("knowledge_search");
            arr[0].GetProperty("inputSchema").GetProperty("properties").GetProperty("query").GetProperty("type").GetString().ShouldBe("string");
            arr[1].GetProperty("inputSchema").GetProperty("type").GetString().ShouldBe("object");
        }

        // tools/call happy path + Wall-3 token scrub
        var (okStatus, okBody) = await PostRpcAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"knowledge_search","arguments":{"query":"docs"}}}""");
        okStatus.ShouldBe(200);
        lastCall.ShouldNotBeNull();
        lastCall.CallKey.ShouldBe("call-rpc-1");
        lastCall.ToolName.ShouldBe("knowledge_search");
        okBody.ShouldNotContain(serverToken);
        okBody.ShouldContain(NodeSecretScrubber.Removed);
        using (var doc = JsonDocument.Parse(okBody))
        {
            var res = doc.RootElement.GetProperty("result");
            res.GetProperty("isError").GetBoolean().ShouldBeFalse();
            res.GetProperty("content")[0].GetProperty("text").GetString()!.ShouldContain("hit for");
        }

        // tools/call error path
        var (_, errBody) = await PostRpcAsync("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"knowledge_search","arguments":{"query":"fail"}}}""");
        using (var doc = JsonDocument.Parse(errBody))
        {
            var res = doc.RootElement.GetProperty("result");
            res.GetProperty("isError").GetBoolean().ShouldBeTrue();
            res.GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("boom");
        }

        // tools/call unknown tool -> JSON-RPC -32602
        var (_, unkToolBody) = await PostRpcAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"terminal","arguments":{}}}""");
        using (var doc = JsonDocument.Parse(unkToolBody))
            doc.RootElement.GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32602);

        // Unknown method -> -32601
        var (_, unkMethodBody) = await PostRpcAsync("""{"jsonrpc":"2.0","id":6,"method":"resources/list"}""");
        using (var doc = JsonDocument.Parse(unkMethodBody))
            doc.RootElement.GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32601);

        // Malformed JSON -> -32700
        var (_, parseErrBody) = await PostRpcAsync("{not-valid-json");
        using (var doc = JsonDocument.Parse(parseErrBody))
            doc.RootElement.GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32700);

        // Wait for prior sequential connection handler teardown before asserting exact concurrency slots.
        await server.WaitForDrainedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // Concurrency cap: 4 active slow calls, 5th gets 429 after the brief slot grace window.
        var inflight = Enumerable.Range(0, NodeAcpLoopbackMcpServer.MaxConcurrentConnections)
            .Select(i => PostRpcAsync($"{{\"jsonrpc\":\"2.0\",\"id\":{100 + i},\"method\":\"tools/call\",\"params\":{{\"name\":\"slow_tool\",\"arguments\":{{}}}}}}"))
            .ToList();
        var firstCompleted = Task.WhenAny(inflight);
        var winner = await Task.WhenAny(slowStarted.Task, firstCompleted).WaitAsync(TimeSpan.FromSeconds(15));
        if (winner != slowStarted.Task)
        {
            var completedCall = await await firstCompleted;
            throw new InvalidOperationException($"Inflight slow_tool call returned before concurrency cap was reached: status={completedCall.Status}, body={completedCall.Body}");
        }

        var (capStatus, _) = await PostRpcAsync("""{"jsonrpc":"2.0","id":999,"method":"ping"}""");
        capStatus.ShouldBe(429);

        releaseSlow.TrySetResult();
        var results = await Task.WhenAll(inflight).WaitAsync(TimeSpan.FromSeconds(15));
        results.ShouldAllBe(r => r.Status == 200);
    }

    [Fact]
    public async Task loopback_server_accepts_full_concurrency_burst_immediately_after_sequential_call()
    {
        var tools = new List<NodeAcpLoopbackToolSpec>
        {
            new("knowledge_search", "Search docs", "{\"type\":\"object\",\"properties\":{}}"),
        };

        await using var server = NodeAcpLoopbackMcpServer.Start(
            "call-burst-1",
            tools,
            (req, _) => Task.FromResult(new NodeAcpLoopbackToolCallResult(req.CallKey, req.RequestId, true, "ok", false)),
            CancellationToken.None);

        using var http = new HttpClient();
        async Task<int> PostPingAsync(int id)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, server.Url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", server.BearerToken);
            req.Content = new StringContent($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"ping\"}}", Encoding.UTF8, "application/json");
            using var resp = await http.SendAsync(req);
            return (int)resp.StatusCode;
        }

        for (var round = 0; round < 5; round++)
        {
            (await PostPingAsync(round * 10)).ShouldBe(200);
            var burst = Enumerable.Range(0, NodeAcpLoopbackMcpServer.MaxConcurrentConnections)
                .Select(i => PostPingAsync(round * 10 + i + 1))
                .ToList();
            var statuses = await Task.WhenAll(burst).WaitAsync(TimeSpan.FromSeconds(10));
            statuses.ShouldAllBe(s => s == 200);
        }
    }

    [Fact]
    public async Task e2e_python_mock_acp_calls_loopback_mcp_and_turn2_uses_fresh_port_and_token()
    {
        var policy = CreateWorkspacePolicy();
        var runner = new NodeAcpRunner(policy);
        var loopbackCalls = new ConcurrentQueue<NodeAcpLoopbackToolCallRequest>();
        var tools = new List<NodeAcpLoopbackToolSpec>
        {
            new("knowledge_search", "Search workspace knowledge base.", "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"}},\"required\":[\"query\"]}"),
        };

        Task<NodeAcpLoopbackToolCallResult> BridgeAsync(NodeAcpLoopbackToolCallRequest call, CancellationToken _)
        {
            loopbackCalls.Enqueue(call);
            return Task.FromResult(new NodeAcpLoopbackToolCallResult(
                call.CallKey,
                call.RequestId,
                Ok: true,
                Content: $"KB_RESULT[{call.CallKey}]: {call.ArgumentsJson}",
                IsError: false));
        }

        // Turn 1: session/new receives ephemeral mcpServers, Python calls initialize, notifications/initialized, tools/list, tools/call.
        var args1 = new AcpTurnStartArgs(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "mock",
            ExistingSessionId: null,
            PromptText: "RUN_LOOPBACK:alpha",
            FallbackHistorySummary: null,
            LoopbackTools: tools);
        var req1 = new NodeToolRequest(
            "call-e2e-1",
            NodeToolNames.AcpTurn,
            JsonSerializer.Serialize(args1, NodeProtocolJsonContext.Default.AcpTurnStartArgs),
            "Mock Loopback Agent",
            TimeoutSeconds: 30);

        var resp1 = await runner.ExecuteTurnAsync(req1, _ => Task.CompletedTask, CancellationToken.None, BridgeAsync);
        resp1.Ok.ShouldBeTrue(resp1.ErrorMessage);
        var reply1 = JsonSerializer.Deserialize(resp1.Content, NodeProtocolJsonContext.Default.AcpTurnReply)!;

        reply1.FinalText.ShouldContain("NOTIF=202");
        reply1.FinalText.ShouldContain("TOOLS=knowledge_search");
        reply1.FinalText.ShouldContain("KB_RESULT[call-e2e-1]");
        reply1.FinalText.ShouldContain("alpha");
        // Verify leaked bearer token echoed by the mock agent was scrubbed by NodeSecretScrubber!
        reply1.FinalText.ShouldContain($"LEAK={NodeSecretScrubber.Removed}");

        var port1 = ParseIntMarker(reply1.FinalText, "PORT=");
        var tokenFp1 = ParseStringMarker(reply1.FinalText, "TOKFP=");
        port1.ShouldBeGreaterThan(0);

        // Turn 1's ephemeral port must be closed immediately after turn completion.
        using (var probe1 = new TcpClient())
            await Should.ThrowAsync<SocketException>(async () => await probe1.ConnectAsync("127.0.0.1", port1));

        // Turn 2: session/load with ExistingSessionId must receive a brand-new ephemeral port & token.
        var args2 = new AcpTurnStartArgs(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "mock",
            ExistingSessionId: reply1.SessionId,
            PromptText: "RUN_LOOPBACK:beta",
            FallbackHistorySummary: null,
            LoopbackTools: tools);
        var req2 = new NodeToolRequest(
            "call-e2e-2",
            NodeToolNames.AcpTurn,
            JsonSerializer.Serialize(args2, NodeProtocolJsonContext.Default.AcpTurnStartArgs),
            "Mock Loopback Agent",
            TimeoutSeconds: 30);

        var resp2 = await runner.ExecuteTurnAsync(req2, _ => Task.CompletedTask, CancellationToken.None, BridgeAsync);
        resp2.Ok.ShouldBeTrue(resp2.ErrorMessage);
        var reply2 = JsonSerializer.Deserialize(resp2.Content, NodeProtocolJsonContext.Default.AcpTurnReply)!;

        reply2.ReCreatedSession.ShouldBeFalse();
        reply2.FinalText.ShouldContain("KB_RESULT[call-e2e-2]");
        reply2.FinalText.ShouldContain("beta");
        reply2.FinalText.ShouldContain($"LEAK={NodeSecretScrubber.Removed}");

        var port2 = ParseIntMarker(reply2.FinalText, "PORT=");
        var tokenFp2 = ParseStringMarker(reply2.FinalText, "TOKFP=");
        tokenFp2.ShouldNotBe(tokenFp1);

        // Turn 2's ephemeral port must also be closed immediately.
        using (var probe2 = new TcpClient())
            await Should.ThrowAsync<SocketException>(async () => await probe2.ConnectAsync("127.0.0.1", port2));

        loopbackCalls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task signalr_client_advertises_workspace_host_without_desktop_tools_and_routes_loopback_calls()
    {
        var policy = CreateWorkspacePolicy();
        var creds = new NodeCredentials("http://localhost:5000", "/hubs/node", Guid.NewGuid(), "wh-box", "msn_test_token_1234567890abcdef1234567890", "msn_test", DateTimeOffset.UtcNow);
        var approvals = new LocalApprovalQueue();
        var executor = new NodeFileToolExecutor(policy, approvals, creds.DeviceName, creds.Token);
        await using var acpRunner = new NodeAcpRunner(policy, approvals: approvals, deviceName: creds.DeviceName, ownToken: creds.Token);

        var fakeWs = new FakeWebSocket();
        var client = new SignalRNodeClient(
            creds,
            policy,
            executor,
            connector: (_, _, _) => Task.FromResult<WebSocket>(fakeWs),
            acpRunner: acpRunner);

        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var runCts = new CancellationTokenSource();
        var runTask = client.RunOnceAsync(runCts.Token, connected);

        // Complete SignalR handshake.
        _ = await fakeWs.ReadSentAsync(TimeSpan.FromSeconds(5));
        fakeWs.EnqueueReceive(Encoding.UTF8.GetBytes("{}\x1e"));

        // Verify NodeHello for WorkspaceHost has ZERO desktop tools, ZERO local MCP, ZERO lan bridge.
        var helloFrame = await fakeWs.ReadSentAsync(TimeSpan.FromSeconds(5));
        var helloEnv = SignalRFraming.ParseEnvelope(helloFrame.AsSpan(0, helloFrame.Length - 1))!;
        helloEnv.Target.ShouldBe(NodeHubMethods.Hello);
        SignalRFraming.TryReadFirstArg(helloEnv, NodeProtocolJsonContext.Default.NodeHello, out var hello).ShouldBeTrue();
        hello!.Profile.ShouldBe(NodeDeviceProfile.WorkspaceHost);
        hello.Posture.Profile.ShouldBe(NodeDeviceProfile.WorkspaceHost);
        hello.Posture.Files.ShouldBe(NodeFilesPosture.Off);
        hello.Posture.Shell.ShouldBe(NodeShellPosture.Off);
        hello.Posture.Screen.ShouldBe(NodeScreenPosture.Off);
        hello.Posture.Cua.ShouldBe(NodeCuaPosture.Off);
        hello.Posture.AllowedRootCount.ShouldBe(0);
        hello.Posture.LocalMcpServerCount.ShouldBe(0);
        hello.Posture.BridgeServiceCount.ShouldBe(0);
        hello.McpServers.ShouldBeNull();
        hello.BridgeServices.ShouldBeNull();
        hello.Capabilities.ShouldNotContain(c => c.StartsWith("device_", StringComparison.Ordinal));
        hello.Capabilities.ShouldNotContain(c => c.StartsWith("bridge_", StringComparison.Ordinal));
        hello.Capabilities.ShouldContain(NodeToolNames.AcpTurn);
        hello.WorkspaceRoots!.Count.ShouldBe(1);
        hello.Agents!.Count.ShouldBe(1);

        await connected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Verify InvokeAcpLoopbackTool <-> DeliverAcpLoopbackToolResult correlation inside SignalRNodeClient.
        var loopbackReq = new NodeAcpLoopbackToolCallRequest("call-sr-1", "req-sr-1", "knowledge_search", "{\"query\":\"abc\"}");
        var invokeTask = client.InvokeAcpLoopbackToolAsync(loopbackReq, CancellationToken.None);

        var sentCallFrame = await fakeWs.ReadSentAsync(TimeSpan.FromSeconds(5));
        var sentCallEnv = SignalRFraming.ParseEnvelope(sentCallFrame.AsSpan(0, sentCallFrame.Length - 1))!;
        sentCallEnv.Target.ShouldBe(NodeHubMethods.InvokeAcpLoopbackTool);
        SignalRFraming.TryReadFirstArg(sentCallEnv, NodeProtocolJsonContext.Default.NodeAcpLoopbackToolCallRequest, out var sentReq).ShouldBeTrue();
        sentReq.ShouldBe(loopbackReq);

        var delivered = new NodeAcpLoopbackToolCallResult("call-sr-1", "req-sr-1", Ok: true, Content: "SR_OK", IsError: false);
        fakeWs.EnqueueReceive(SignalRFraming.EncodeAcpLoopbackToolResult(delivered));

        var result = await invokeTask.WaitAsync(TimeSpan.FromSeconds(5));
        result.ShouldBe(delivered);

        // Verify WorkspaceHost rejects desktop device_* tool invocations even if sent directly.
        var deviceReq = new NodeToolRequest("call-dev-1", NodeToolNames.Status, "{}", null, 15);
        var execJson = JsonSerializer.Serialize(new { type = SignalRFraming.TypeInvocation, target = NodeHubMethods.ExecuteTool, arguments = new[] { deviceReq } });
        fakeWs.EnqueueReceive(SignalRFraming.EncodeBytes(Encoding.UTF8.GetBytes(execJson)));

        var toolResultFrame = await fakeWs.ReadSentAsync(TimeSpan.FromSeconds(5));
        var toolResultEnv = SignalRFraming.ParseEnvelope(toolResultFrame.AsSpan(0, toolResultFrame.Length - 1))!;
        toolResultEnv.Target.ShouldBe(NodeHubMethods.ReportToolResult);
        SignalRFraming.TryReadFirstArg(toolResultEnv, NodeProtocolJsonContext.Default.NodeToolResponse, out var devResp).ShouldBeTrue();
        devResp!.Ok.ShouldBeFalse();
        devResp.ErrorCode.ShouldBe(NodeToolErrorCode.PolicyOff);

        await runCts.CancelAsync();
        try { await runTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
    }

    private static int ParseIntMarker(string text, string key) =>
        int.Parse(ParseStringMarker(text, key));

    private static string ParseStringMarker(string text, string key)
    {
        var idx = text.IndexOf(key, StringComparison.Ordinal);
        idx.ShouldBeGreaterThanOrEqualTo(0, $"Marker '{key}' not found in '{text}'.");
        var start = idx + key.Length;
        var end = text.IndexOfAny([' ', '\r', '\n'], start);
        return end < 0 ? text[start..] : text[start..end];
    }

    private static async Task<int> SendRawHttpAndReadStatusAsync(int port, string rawRequest)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", port);
        await using var stream = tcp.GetStream();
        var bytes = Encoding.ASCII.GetBytes(rawRequest);
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();

        var buf = new byte[1024];
        var read = await stream.ReadAsync(buf);
        var response = Encoding.ASCII.GetString(buf, 0, read);
        var parts = response.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        parts.Length.ShouldBeGreaterThanOrEqualTo(2, $"Unexpected HTTP response: {response}");
        return int.Parse(parts[1]);
    }

    private sealed class FakeWebSocket : WebSocket
    {
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>();
        private WebSocketState _state = WebSocketState.Open;

        public void EnqueueReceive(byte[] frame) => _incoming.Writer.TryWrite(frame);
        public async Task<byte[]> ReadSentAsync(TimeSpan timeout) =>
            await _outgoing.Reader.ReadAsync().AsTask().WaitAsync(timeout);

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort() { _state = WebSocketState.Aborted; _incoming.Writer.TryComplete(); }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            _incoming.Writer.TryComplete();
            return Task.CompletedTask;
        }
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => CloseAsync(closeStatus, statusDescription, cancellationToken);
        public override void Dispose() { _state = WebSocketState.Closed; _incoming.Writer.TryComplete(); }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            try
            {
                var data = await _incoming.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                data.CopyTo(buffer.Array!, buffer.Offset);
                return new WebSocketReceiveResult(data.Length, WebSocketMessageType.Text, endOfMessage: true);
            }
            catch (ChannelClosedException)
            {
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, endOfMessage: true, WebSocketCloseStatus.NormalClosure, "closed");
            }
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            var copy = buffer.AsSpan().ToArray();
            _outgoing.Writer.TryWrite(copy);
            return Task.CompletedTask;
        }
    }

    private const string MockLoopbackAcpPythonScript = """
import hashlib, json, sys, urllib.parse, urllib.request

mcp_url = None
mcp_token = None

def send(obj):
    sys.stdout.write(json.dumps(obj) + "\n")
    sys.stdout.flush()

def emit_text(text):
    send({
        "jsonrpc": "2.0",
        "method": "session/update",
        "params": {"update": {"sessionUpdate": "agent_message_chunk", "content": {"type": "text", "text": text}}}
    })

def post_mcp(payload):
    data = json.dumps(payload).encode("utf-8")
    req = urllib.request.Request(
        mcp_url,
        data=data,
        headers={
            "Content-Type": "application/json",
            "Authorization": f"Bearer {mcp_token}",
        },
        method="POST",
    )
    with urllib.request.urlopen(req, timeout=10) as resp:
        body = resp.read().decode("utf-8")
        return resp.status, (json.loads(body) if body else None)

def capture_mcp(params):
    global mcp_url, mcp_token
    servers = params.get("mcpServers") or []
    for s in servers:
        if s.get("name") == "meshstead" and s.get("type") == "http":
            mcp_url = s["url"]
            for h in s.get("headers") or []:
                if h.get("name", "").lower() == "authorization":
                    mcp_token = h["value"].split(" ", 1)[1]

for line in sys.stdin:
    line = line.strip()
    if not line:
        continue
    msg = json.loads(line)
    method = msg.get("method")
    req_id = msg.get("id")
    params = msg.get("params", {})

    if method == "initialize":
        send({"jsonrpc": "2.0", "id": req_id, "result": {
            "protocolVersion": 1,
            "agentCapabilities": {"loadSession": True},
            "agentInfo": {"name": "mock-loopback-acp"}
        }})
    elif method == "session/new":
        capture_mcp(params)
        send({"jsonrpc": "2.0", "id": req_id, "result": {"sessionId": "loopback-session-1"}})
    elif method == "session/load":
        capture_mcp(params)
        send({"jsonrpc": "2.0", "id": req_id, "result": {}})
    elif method == "session/prompt":
        text = params["prompt"][0]["text"]
        query = text.split(":", 1)[1] if ":" in text else text
        port = urllib.parse.urlparse(mcp_url).port
        tok_fp = hashlib.sha256(mcp_token.encode("utf-8")).hexdigest()[:12]

        st_init, _ = post_mcp({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {}})
        assert st_init == 200
        st_notif, _ = post_mcp({"jsonrpc": "2.0", "method": "notifications/initialized"})
        st_list, list_resp = post_mcp({"jsonrpc": "2.0", "id": 2, "method": "tools/list"})
        assert st_list == 200
        tool_names = ",".join(t["name"] for t in list_resp["result"]["tools"])

        st_call, call_resp = post_mcp({
            "jsonrpc": "2.0",
            "id": 3,
            "method": "tools/call",
            "params": {"name": "knowledge_search", "arguments": {"query": query}}
        })
        assert st_call == 200
        result_text = call_resp["result"]["content"][0]["text"]
        emit_text(f"PORT={port} TOKFP={tok_fp} NOTIF={st_notif} TOOLS={tool_names} RES={result_text} LEAK={mcp_token}")
        send({"jsonrpc": "2.0", "id": req_id, "result": {"stopReason": "end_turn"}})
""";
}
