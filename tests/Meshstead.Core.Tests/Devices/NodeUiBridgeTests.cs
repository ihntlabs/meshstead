using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Meshstead.Node;
using Meshstead.NodeProtocol;

namespace Meshstead.Core.Tests.Devices;

public sealed class NodeUiBridgeTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _fakeHome;
    private readonly string _configDir;

    public NodeUiBridgeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "msn-uibridge-" + Guid.NewGuid().ToString("N")[..8]);
        _fakeHome = Path.Combine(_tempDir, "home");
        _configDir = Path.Combine(_fakeHome, ".config", "meshstead-node");
        Directory.CreateDirectory(_fakeHome);
        Directory.CreateDirectory(_configDir);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(_configDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task bridge_starts_unpaired_pairs_hot_reloads_policy_unpairs_and_exits_on_eof()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var storage = new NodeStorage(_configDir, _fakeHome, NullNodeKeychain.Instance);
        var allowedProject = Path.Combine(_fakeHome, "src", "my-app");
        Directory.CreateDirectory(allowedProject);

        using var input = new AsyncQueueTextReader();
        var events = new List<UiBridgeEvent>();
        using var output = new EventCapturingWriter(events);

        var pairedCreds = new NodeCredentials(
            "https://meshstead.example.com",
            "/hubs/node",
            Guid.NewGuid(),
            "Work Laptop",
            "msn_token_0123456789abcdef0123456789abcdef",
            "msn_toke",
            clock.GetUtcNow());

        await using var host = new NodeUiBridgeHost(
            storage,
            input,
            output,
            pairHandler: (_, _, _, _) => Task.FromResult(new NodePairClient.ExchangeOutcome(true, pairedCreds)),
            connectLoopOverride: async (creds, holder, exec, leases, onStateChanged, register, ct) =>
            {
                onStateChanged();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); } catch (OperationCanceledException) { }
            },
            clock: clock);

        var runTask = host.RunAsync(CancellationToken.None);

        // 1. Initial status ("unpaired") + policy emitted.
        var initialStatus = await output.WaitForAsync(e => e.Type == "status", TimeSpan.FromSeconds(5));
        initialStatus.Status!.State.ShouldBe("unpaired");
        initialStatus.Status.Connected.ShouldBeFalse();
        await output.WaitForAsync(e => e.Type == "policy", TimeSpan.FromSeconds(5));

        // 2. Pair command saves credentials and enters connecting loop.
        input.Enqueue(SerializeCmd(new UiBridgeCommand(
            "pair",
            RequestId: "r-pair",
            ServerUrl: "https://meshstead.example.com",
            Code: "MSN-ABCD-EFGH",
            DeviceName: "Work Laptop")));

        var pairResult = await output.WaitForAsync(e => e.Type == "command_result" && e.RequestId == "r-pair", TimeSpan.FromSeconds(5));
        pairResult.Ok.ShouldBe(true);
        storage.LoadCredentials(out _).ShouldNotBeNull();

        // 3. Reject $HOME as AllowInRoots.
        var realHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        input.Enqueue(SerializeCmd(new UiBridgeCommand(
            "update_policy",
            RequestId: "r-bad-pol",
            Policy: new NodePolicyConfig
            {
                Files = NodeFilesPosture.AllowInRoots,
                AllowInRoots = [string.IsNullOrWhiteSpace(realHome) ? "/" : realHome],
            })));
        var badPol = await output.WaitForAsync(e => e.Type == "command_result" && e.RequestId == "r-bad-pol", TimeSpan.FromSeconds(5));
        badPol.Ok.ShouldBe(false);

        // 4. Valid policy hot-reload updates live PolicyHolder + grants CUA -> then turning CUA Off revokes active lease.
        host.CuaLeaseManager.Grant(TimeSpan.FromMinutes(5), "jules");
        input.Enqueue(SerializeCmd(new UiBridgeCommand(
            "update_policy",
            RequestId: "r-good-pol",
            Policy: new NodePolicyConfig
            {
                Files = NodeFilesPosture.AllowInRoots,
                Shell = NodeShellPosture.Ask,
                Screen = NodeScreenPosture.Ask,
                Cua = NodeCuaPosture.Off,
                AllowInRoots = [allowedProject],
            })));
        var goodPol = await output.WaitForAsync(e => e.Type == "command_result" && e.RequestId == "r-good-pol", TimeSpan.FromSeconds(5));
        goodPol.Ok.ShouldBe(true);
        host.PolicyHolder.Current.FilesPosture.ShouldBe(NodeFilesPosture.AllowInRoots);
        host.PolicyHolder.Current.ShellPosture.ShouldBe(NodeShellPosture.Ask);
        host.CuaLeaseManager.TryGetActive(out _).ShouldBeFalse();

        // 5. Unpair clears credentials and returns to unpaired.
        input.Enqueue(SerializeCmd(new UiBridgeCommand("unpair", RequestId: "r-unpair")));
        var unpairRes = await output.WaitForAsync(e => e.Type == "command_result" && e.RequestId == "r-unpair", TimeSpan.FromSeconds(5));
        unpairRes.Ok.ShouldBe(true);
        storage.LoadCredentials(out _).ShouldBeNull();
        var afterUnpair = await output.WaitForAsync(
            e => e.Type == "status" && e.Status?.State == "unpaired" && events.Count(x => x.Type == "status") >= 2,
            TimeSpan.FromSeconds(5));
        afterUnpair.Status!.State.ShouldBe("unpaired");

        // 6. EOF on stdin shuts down cleanly.
        input.Complete();
        var exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        exitCode.ShouldBe(0);
    }

    [Fact]
    public async Task bridge_decide_supports_custom_lease_minutes_and_once_only_zero_minutes()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeClock(now);
        var storage = new NodeStorage(_configDir, _fakeHome, NullNodeKeychain.Instance);
        storage.SavePolicyConfig(new NodePolicyConfig { Cua = NodeCuaPosture.Lease, CuaLeaseMinutes = 5 });

        using var input = new AsyncQueueTextReader();
        var events = new List<UiBridgeEvent>();
        using var output = new EventCapturingWriter(events);

        await using var host = new NodeUiBridgeHost(
            storage,
            input,
            output,
            clock: clock);

        var runTask = host.RunAsync(CancellationToken.None);
        await output.WaitForAsync(e => e.Type == "policy", TimeSpan.FromSeconds(5));

        var runner = new NodeCuaRunner(
            host.PolicyHolder,
            host.Approvals,
            host.CuaLeaseManager,
            new CuaDriverMcpClient(host.PolicyHolder, clock: clock),
            onLocalPrompt: prompt => output.EmitSyntheticApproval(prompt),
            clock: clock);

        // 1. Grant with explicit LeaseMinutes = 0 -> single action succeeds without opening a lease.
        var waitTask1 = runner.ExecuteAsync(
            new NodeToolRequest("c1", NodeToolNames.Cua, """{"action":"wait","ms":50}""", "jules", 30),
            null,
            CancellationToken.None);

        var req1 = await output.WaitForAsync(e => e.Type == "approval_requested", TimeSpan.FromSeconds(5));
        input.Enqueue(SerializeCmd(new UiBridgeCommand(
            "decide",
            RequestId: "d1",
            ApprovalId: req1.Approval!.ApprovalId,
            Decision: NodeApprovalDecision.AllowOnce,
            LeaseMinutes: 0)));

        var res1 = await waitTask1;
        res1.Ok.ShouldBeTrue();
        host.CuaLeaseManager.TryGetActive(out _).ShouldBeFalse();

        // 2. Grant with explicit LeaseMinutes = 2 -> opens a 2-minute lease.
        var waitTask2 = runner.ExecuteAsync(
            new NodeToolRequest("c2", NodeToolNames.Cua, """{"action":"wait","ms":50}""", "jules", 30),
            null,
            CancellationToken.None);

        var req2 = await output.WaitForAsync(
            e => e.Type == "approval_requested" && e.Approval!.ApprovalId != req1.Approval!.ApprovalId,
            TimeSpan.FromSeconds(5));
        input.Enqueue(SerializeCmd(new UiBridgeCommand(
            "decide",
            RequestId: "d2",
            ApprovalId: req2.Approval!.ApprovalId,
            Decision: NodeApprovalDecision.AllowOnce,
            LeaseMinutes: 2)));

        var res2 = await waitTask2;
        res2.Ok.ShouldBeTrue();
        host.CuaLeaseManager.TryGetActive(out var exp).ShouldBeTrue();
        exp.ShouldBe(now + TimeSpan.FromMinutes(2));

        // 3. revoke_cua revokes the active lease.
        input.Enqueue(SerializeCmd(new UiBridgeCommand("revoke_cua", RequestId: "r-rev")));
        var revRes = await output.WaitForAsync(e => e.Type == "command_result" && e.RequestId == "r-rev", TimeSpan.FromSeconds(5));
        revRes.Ok.ShouldBe(true);
        host.CuaLeaseManager.TryGetActive(out _).ShouldBeFalse();

        input.Enqueue(SerializeCmd(new UiBridgeCommand("shutdown", RequestId: "r-stop")));
        var exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        exitCode.ShouldBe(0);
    }

    [Fact]
    public async Task bridge_handles_local_mcp_presets_add_policy_preserve_lease_revoke_and_remove()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var storage = new NodeStorage(_configDir, _fakeHome, NullNodeKeychain.Instance);

        using var input = new AsyncQueueTextReader();
        var events = new List<UiBridgeEvent>();
        using var output = new EventCapturingWriter(events);

        await using var host = new NodeUiBridgeHost(
            storage,
            input,
            output,
            clock: clock,
            mcpClientFactory: cfg => new NodeMcpClient(cfg.Slug, new StubMcpTransport()));
        var runTask = host.RunAsync(CancellationToken.None);
        await output.WaitForAsync(e => e.Type == "status", TimeSpan.FromSeconds(5));

        // 1. mcp_presets returns Blender first.
        input.Enqueue(SerializeCmd(new UiBridgeCommand("mcp_presets", RequestId: "r-presets")));
        var presetsEv = await output.WaitForAsync(e => e.Type == "mcp_presets" && e.RequestId == "r-presets", TimeSpan.FromSeconds(5));
        presetsEv.McpPresets.ShouldNotBeNull();
        presetsEv.McpPresets[0].Id.ShouldBe("blender");

        // 2. add_mcp_server adds Blender preset.
        input.Enqueue(SerializeCmd(new UiBridgeCommand("add_mcp_server", RequestId: "r-add", PresetId: "blender")));
        var addRes = await output.WaitForAsync(e => e.Type == "command_result" && e.RequestId == "r-add", TimeSpan.FromSeconds(5));
        addRes.Ok.ShouldBe(true);
        host.PolicyHolder.Current.LocalMcpServers.Count.ShouldBe(1);
        host.PolicyHolder.Current.LocalMcpServers[0].Slug.ShouldBe("blender");

        // 3. update_policy without localMcpServers preserves existing localMcpServers.
        input.Enqueue(SerializeCmd(new UiBridgeCommand("update_policy", RequestId: "r-pol", Policy: new NodePolicyConfig { Files = NodeFilesPosture.Ask })));
        var polRes = await output.WaitForAsync(e => e.Type == "command_result" && e.RequestId == "r-pol", TimeSpan.FromSeconds(5));
        polRes.Ok.ShouldBe(true);
        host.PolicyHolder.Current.LocalMcpServers.Count.ShouldBe(1);

        // 4. revoke_mcp_lease revokes active MCP lease.
        host.McpLeaseManager.Grant("blender", TimeSpan.FromMinutes(10));
        host.McpLeaseManager.TryGetActive("blender", out _).ShouldBeTrue();
        input.Enqueue(SerializeCmd(new UiBridgeCommand("revoke_mcp_lease", RequestId: "r-rev", Slug: "blender")));
        var revRes = await output.WaitForAsync(e => e.Type == "command_result" && e.RequestId == "r-rev", TimeSpan.FromSeconds(5));
        revRes.Ok.ShouldBe(true);
        host.McpLeaseManager.TryGetActive("blender", out _).ShouldBeFalse();

        // 5. remove_mcp_server removes blender.
        input.Enqueue(SerializeCmd(new UiBridgeCommand("remove_mcp_server", RequestId: "r-rm", Slug: "blender")));
        var rmRes = await output.WaitForAsync(e => e.Type == "command_result" && e.RequestId == "r-rm", TimeSpan.FromSeconds(5));
        rmRes.Ok.ShouldBe(true);
        host.PolicyHolder.Current.LocalMcpServers.ShouldBeEmpty();

        input.Enqueue(SerializeCmd(new UiBridgeCommand("shutdown", RequestId: "r-stop")));
        var exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        exitCode.ShouldBe(0);
    }

    private static string SerializeCmd(UiBridgeCommand cmd) =>
        JsonSerializer.Serialize(cmd, NodeProtocolJsonContext.Default.UiBridgeCommand);

    private sealed class AsyncQueueTextReader : TextReader
    {
        private readonly Channel<string?> _channel = Channel.CreateUnbounded<string?>();

        public void Enqueue(string line) => _channel.Writer.TryWrite(line);
        public void Complete() => _channel.Writer.TryComplete();

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            while (await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_channel.Reader.TryRead(out var line))
                    return line;
            }
            return null;
        }
    }

    private sealed class EventCapturingWriter(List<UiBridgeEvent> events) : TextWriter
    {
        private readonly SemaphoreSlim _signal = new(0);
        private readonly Lock _lock = new();

        public override Encoding Encoding => Encoding.UTF8;

        public void EmitSyntheticApproval(NodeApprovalPrompt prompt)
        {
            lock (_lock)
                events.Add(new UiBridgeEvent("approval_requested", Approval: prompt));
            _signal.Release();
        }

        public override void WriteLine(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var ev = JsonSerializer.Deserialize(value, NodeProtocolJsonContext.Default.UiBridgeEvent);
            if (ev is null) return;
            lock (_lock)
                events.Add(ev);
            _signal.Release();
        }

        public async Task<UiBridgeEvent> WaitForAsync(Func<UiBridgeEvent, bool> predicate, TimeSpan timeout)
        {
            var deadline = DateTimeOffset.UtcNow + timeout;
            while (true)
            {
                lock (_lock)
                {
                    var match = events.LastOrDefault(predicate);
                    if (match is not null)
                        return match;
                }

                var remaining = deadline - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException("Timed out waiting for matching UiBridgeEvent.");

                await _signal.WaitAsync(remaining).ConfigureAwait(false);
            }
        }
    }

    private sealed class FakeClock(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class StubMcpTransport : INodeMcpTransport
    {
        public bool IsConnected { get; private set; }
        public Task EnsureConnectedAsync(CancellationToken ct) { IsConnected = true; return Task.CompletedTask; }

        public Task<McpJsonRpcResponse> SendRequestAsync(string requestJson, int expectedId, CancellationToken ct)
        {
            using var doc = JsonDocument.Parse(requestJson);
            var id = doc.RootElement.GetProperty("id").GetInt32();
            var method = doc.RootElement.GetProperty("method").GetString();
            var resultJson = method switch
            {
                "initialize" => """{"protocolVersion":"2024-11-05"}""",
                "tools/list" => """{"tools":[]}""",
                _ => """{"content":[]}""",
            };
            return Task.FromResult(new McpJsonRpcResponse("2.0", id, JsonDocument.Parse(resultJson).RootElement));
        }

        public Task SendNotificationAsync(string notificationJson, CancellationToken ct) => Task.CompletedTask;
        public void Reset() => IsConnected = false;
        public ValueTask DisposeAsync() { Reset(); return ValueTask.CompletedTask; }
    }
}
