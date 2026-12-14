using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Meshstead.Node;
using Meshstead.NodeProtocol;

namespace Meshstead.Core.Tests.Devices;

/// <summary>
/// Phase 4 unit tests covering <see cref="NodePolicy.EvaluateCua"/>, <see cref="NodeCuaLeaseManager"/>,
/// <see cref="CuaDriverMcpClient"/>, <see cref="NodeCuaRunner"/>, and <c>revoke-cua</c> control IPC.
/// </summary>
public sealed class NodeCuaTests : IDisposable
{
    private static readonly byte[] MinimalValidPng =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82,
    ];

    private readonly string _tempRoot;
    private readonly string _fakeHome;
    private readonly string _configDir;

    public NodeCuaTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "meshstead-node-cua-" + Guid.NewGuid().ToString("N")[..8]);
        _fakeHome = Path.Combine(_tempRoot, "home");
        _configDir = Path.Combine(_fakeHome, ".config", "meshstead-node");
        Directory.CreateDirectory(_fakeHome);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    // -------------------------------------------------------------------------
    // 1. NodePolicy.EvaluateCua & Protocol Models
    // -------------------------------------------------------------------------

    [Fact]
    public void cua_defaults_to_off_with_actionable_hint_and_fail_closed_disables_cua()
    {
        var defaultPolicy = NodePolicy.Create(new NodePolicyConfig(), _fakeHome, _configDir);
        defaultPolicy.CuaPosture.ShouldBe(NodeCuaPosture.Off);
        defaultPolicy.CuaLeaseMinutes.ShouldBe(NodeLimits.DefaultCuaLeaseMinutes);
        defaultPolicy.ToPosture().Cua.ShouldBe(NodeCuaPosture.Off);

        var eval = defaultPolicy.EvaluateCua("list_windows");
        eval.Decision.ShouldBe(PolicyDecision.Deny);
        eval.Reason.ShouldContain("meshstead-node policy set-cua lease");

        var failClosed = NodePolicy.FailClosed(_fakeHome, _configDir);
        failClosed.CuaPosture.ShouldBe(NodeCuaPosture.Off);
        failClosed.ToPosture().Cua.ShouldBe(NodeCuaPosture.Off);
    }

    [Theory]
    [InlineData(0, NodeLimits.DefaultCuaLeaseMinutes)]
    [InlineData(-5, NodeLimits.DefaultCuaLeaseMinutes)]
    [InlineData(1, 1)]
    [InlineData(10, 10)]
    [InlineData(15, 15)]
    [InlineData(60, NodeLimits.MaxCuaLeaseMinutes)]
    public void cua_lease_minutes_is_clamped_between_1_and_15(int configured, int expected)
    {
        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            Cua = NodeCuaPosture.Lease,
            CuaLeaseMinutes = configured,
        }, _fakeHome, _configDir);

        policy.CuaLeaseMinutes.ShouldBe(expected);
    }

    [Theory]
    [InlineData("1Password", null)]
    [InlineData("Bitwarden", null)]
    [InlineData("KeePass", null)]
    [InlineData("KeePassXC.exe", null)]
    [InlineData("LastPass", null)]
    [InlineData("Dashlane", null)]
    [InlineData("Enpass", null)]
    [InlineData("Proton Pass", null)]
    [InlineData("Keychain Access", null)]
    [InlineData("Passwords", null)]
    [InlineData("Credential Manager", null)]
    [InlineData("Seahorse", null)]
    [InlineData("polkit-gnome-authentication-agent", null)]
    [InlineData("gksudo", null)]
    [InlineData("sudo", null)]
    [InlineData("UAC", null)]
    [InlineData("consent.exe", null)]
    [InlineData("SecurityAgent", null)]
    [InlineData("AuthHost", null)]
    [InlineData("meshstead-node", null)]
    [InlineData("Firefox", "1Password Vault - Unlock")]
    public void hard_blocked_cua_apps_are_never_overridable_by_allowlist(string appName, string? windowTitle)
    {
        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            Cua = NodeCuaPosture.Lease,
            CuaAllowedApps = [appName, "1Password", "Bitwarden", "Firefox"],
        }, _fakeHome, _configDir);

        NodePolicy.IsHardBlockedCuaApp(appName, windowTitle).ShouldBeTrue();
        var eval = policy.EvaluateCua("click", appName, windowTitle);
        eval.Decision.ShouldBe(PolicyDecision.Deny);
    }

    [Fact]
    public void cua_denied_and_allowed_app_lists_are_enforced_with_exempt_meta_actions()
    {
        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            Cua = NodeCuaPosture.Lease,
            CuaAllowedApps = ["Notes", "Firefox"],
            CuaDeniedApps = ["Slack", "Private Window"],
        }, _fakeHome, _configDir);

        policy.EvaluateCua("click", "Notes", "Todo").Decision.ShouldBe(PolicyDecision.Allow);
        policy.EvaluateCua("click", "Slack", "General").Decision.ShouldBe(PolicyDecision.Deny);
        policy.EvaluateCua("click", "Firefox", "Private Window").Decision.ShouldBe(PolicyDecision.Deny);
        policy.EvaluateCua("click", "Terminal", "bash").Decision.ShouldBe(PolicyDecision.Deny);
        policy.EvaluateCua("click", null, null).Decision.ShouldBe(PolicyDecision.Deny);

        // Non-window meta actions remain allowed when CuaAllowedApps is configured.
        policy.EvaluateCua("list_windows", null, null).Decision.ShouldBe(PolicyDecision.Allow);
        policy.EvaluateCua("wait", null, null).Decision.ShouldBe(PolicyDecision.Allow);
        policy.EvaluateCua("revoke_lease", null, null).Decision.ShouldBe(PolicyDecision.Allow);
    }

    [Fact]
    public void cua_ask_posture_asks_on_actions_but_allows_revoke_lease()
    {
        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            Cua = NodeCuaPosture.Ask,
        }, _fakeHome, _configDir);

        policy.EvaluateCua("click", "Notes", "Doc").Decision.ShouldBe(PolicyDecision.Ask);
        policy.EvaluateCua("list_windows").Decision.ShouldBe(PolicyDecision.Ask);
        policy.EvaluateCua("revoke_lease").Decision.ShouldBe(PolicyDecision.Allow);
    }

    [Fact]
    public void device_cua_args_roundtrip_via_aot_json_context_with_numeric_or_string_window_id()
    {
        var jsonNum = """{"action":"click","pid":42,"window_id":98765,"x":10.5,"y":20,"delivery_mode":"foreground","keys":["Ctrl","C"],"share":true}""";
        var parsedNum = JsonSerializer.Deserialize(jsonNum, NodeProtocolJsonContext.Default.DeviceCuaArgs);
        parsedNum.ShouldNotBeNull();
        parsedNum.Action.ShouldBe("click");
        parsedNum.Pid.ShouldBe(42);
        parsedNum.WindowId.ShouldBe("98765");
        parsedNum.X.ShouldBe(10.5);
        parsedNum.Y.ShouldBe(20);
        parsedNum.DeliveryMode.ShouldBe("foreground");
        parsedNum.Keys.ShouldBe(["Ctrl", "C"]);
        parsedNum.Share.ShouldBe(true);

        var jsonStr = """{"action":"capture","window_id":"win-abc","since":123,"include_screenshot":false}""";
        var parsedStr = JsonSerializer.Deserialize(jsonStr, NodeProtocolJsonContext.Default.DeviceCuaArgs);
        parsedStr.ShouldNotBeNull();
        parsedStr.WindowId.ShouldBe("win-abc");
        parsedStr.Since.ShouldBe("123");
        parsedStr.IncludeScreenshot.ShouldBe(false);

        NodeToolNames.Phase4All.ShouldContain(NodeToolNames.Cua);
    }

    // -------------------------------------------------------------------------
    // 2. NodeCuaLeaseManager
    // -------------------------------------------------------------------------

    [Fact]
    public void lease_manager_tracks_grant_expiration_and_revocation_via_time_provider()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var leases = new NodeCuaLeaseManager(clock);

        leases.TryGetActive(out _).ShouldBeFalse();
        Should.Throw<ArgumentOutOfRangeException>(() => leases.Grant(TimeSpan.Zero));

        var expires = leases.Grant(TimeSpan.FromMinutes(5), "jules", "fill form");
        expires.ShouldBe(clock.GetUtcNow() + TimeSpan.FromMinutes(5));

        leases.TryGetActive(out var activeExp).ShouldBeTrue();
        activeExp.ShouldBe(expires);

        clock.Advance(TimeSpan.FromMinutes(4));
        leases.TryGetActive(out _).ShouldBeTrue();

        clock.Advance(TimeSpan.FromMinutes(1));
        leases.TryGetActive(out _).ShouldBeFalse();

        // Grant again and revoke immediately.
        leases.Grant(TimeSpan.FromMinutes(5), "jules", "click button");
        leases.Revoke("user cancelled").ShouldBeTrue();
        leases.LastRevokeReason.ShouldBe("user cancelled");
        leases.TryGetActive(out _).ShouldBeFalse();
        leases.Revoke("second revoke").ShouldBeFalse();
    }

    // -------------------------------------------------------------------------
    // 3. CuaDriverMcpClient (discovery, handshake, alias resolution, timeouts)
    // -------------------------------------------------------------------------

    [Fact]
    public void driver_discovery_respects_priority_order()
    {
        var existing = new HashSet<string>(StringComparer.Ordinal)
        {
            "/custom/cua-driver",
            "/usr/local/bin/cua-driver",
            "/home/u/.local/bin/cua-driver",
            "/home/u/.cua/bin/cua-driver",
        };

        // 1. Explicit CuaDriverPath wins.
        CuaDriverMcpClient.DiscoverDriverPath(
            "/custom/cua-driver",
            isWindows: false,
            pathEnv: "/usr/local/bin",
            homeDir: "/home/u",
            localAppData: null,
            fileExists: existing.Contains).ShouldBe("/custom/cua-driver");

        // 2. Explicit non-existent CuaDriverPath fails closed instead of falling back silently.
        CuaDriverMcpClient.DiscoverDriverPath(
            "/missing/cua-driver",
            isWindows: false,
            pathEnv: "/usr/local/bin",
            homeDir: "/home/u",
            localAppData: null,
            fileExists: existing.Contains).ShouldBeNull();

        // 3. PATH wins over ~/.local/bin and ~/.cua/bin.
        CuaDriverMcpClient.DiscoverDriverPath(
            null,
            isWindows: false,
            pathEnv: "/usr/local/bin",
            homeDir: "/home/u",
            localAppData: null,
            fileExists: existing.Contains).ShouldBe("/usr/local/bin/cua-driver");

        // 4. ~/.local/bin wins over ~/.cua/bin when not in PATH.
        CuaDriverMcpClient.DiscoverDriverPath(
            null,
            isWindows: false,
            pathEnv: "/empty",
            homeDir: "/home/u",
            localAppData: null,
            fileExists: existing.Contains).ShouldBe("/home/u/.local/bin/cua-driver");

        // 5. ~/.cua/bin fallback.
        existing.Remove("/home/u/.local/bin/cua-driver");
        CuaDriverMcpClient.DiscoverDriverPath(
            null,
            isWindows: false,
            pathEnv: "/empty",
            homeDir: "/home/u",
            localAppData: null,
            fileExists: existing.Contains).ShouldBe("/home/u/.cua/bin/cua-driver");

        // 6. Windows %LOCALAPPDATA%\cua\bin fallback.
        var winLocalAppData = Path.Combine("C:", "Users", "u", "AppData", "Local");
        var winPath = Path.Combine(winLocalAppData, "cua", "bin", "cua-driver.exe");
        CuaDriverMcpClient.DiscoverDriverPath(
            null,
            isWindows: true,
            pathEnv: "",
            homeDir: Path.Combine("C:", "Users", "u"),
            localAppData: winLocalAppData,
            fileExists: p => string.Equals(p, winPath, StringComparison.OrdinalIgnoreCase)).ShouldBe(winPath);
    }

    [Fact]
    public async Task mcp_client_performs_lazy_handshake_resolves_tool_aliases_and_resets_on_timeout_or_eof()
    {
        var policy = NodePolicy.Create(new NodePolicyConfig { Cua = NodeCuaPosture.Lease }, _fakeHome, _configDir);
        var transport = new FakeCuaTransport(["list_windows", "get_window_state", "type", "key", "click"]);
        await using var client = new CuaDriverMcpClient(policy, transport, callTimeout: TimeSpan.FromMilliseconds(150));

        using var emptyArgs = JsonDocument.Parse("""{"text":"hello"}""");
        var res = await client.CallToolAsync("type", emptyArgs.RootElement, CancellationToken.None);
        res.Ok.ShouldBeTrue();
        transport.ReceivedMethods.ShouldBe(["initialize", "notifications/initialized", "tools/list", "tools/call"]);
        transport.CalledToolNames.ShouldBe(["type"]); // resolved alias "type" instead of "type_text"

        // Second call reuses initialized session and resolves "press_key" -> "key".
        using var keyArgs = JsonDocument.Parse("""{"key":"Enter"}""");
        var keyRes = await client.CallToolAsync("press_key", keyArgs.RootElement, CancellationToken.None);
        keyRes.Ok.ShouldBeTrue();
        transport.CalledToolNames.ShouldBe(["type", "key"]);
        transport.StartCount.ShouldBe(1);

        // Simulate hung subprocess -> strict timeout kills/resets process.
        transport.HangNextCall = true;
        var timedOut = await client.CallToolAsync("click", emptyArgs.RootElement, CancellationToken.None);
        timedOut.Ok.ShouldBeFalse();
        timedOut.ErrorCode.ShouldBe(NodeToolErrorCode.TimedOut);
        transport.KillCount.ShouldBe(1);
        transport.IsRunning.ShouldBeFalse();

        // Next call lazily restarts & re-initializes cleanly.
        transport.HangNextCall = false;
        var recovered = await client.CallToolAsync("click", emptyArgs.RootElement, CancellationToken.None);
        recovered.Ok.ShouldBeTrue();
        transport.StartCount.ShouldBe(2);

        // Broken pipe (EOF) resets cleanly too.
        transport.ClosePipeNextCall = true;
        var broken = await client.CallToolAsync("click", emptyArgs.RootElement, CancellationToken.None);
        broken.Ok.ShouldBeFalse();
        broken.ErrorCode.ShouldBe(NodeToolErrorCode.ProcessFailed);
        transport.KillCount.ShouldBe(2);
    }

    [Fact]
    public async Task mcp_client_validates_png_signature_and_driver_unavailable()
    {
        var policy = NodePolicy.Create(new NodePolicyConfig { Cua = NodeCuaPosture.Lease }, _fakeHome, _configDir);

        // Missing binary returns DriverUnavailable.
        var unavailableTransport = new FakeCuaTransport(["list_windows"]) { FailStartAsUnavailable = true };
        await using var unavailableClient = new CuaDriverMcpClient(policy, unavailableTransport);
        using var args = JsonDocument.Parse("{}");
        var missingRes = await unavailableClient.CallToolAsync("list_windows", args.RootElement, CancellationToken.None);
        missingRes.Ok.ShouldBeFalse();
        missingRes.ErrorCode.ShouldBe(NodeToolErrorCode.DriverUnavailable);

        // Invalid PNG magic bytes rejected.
        var badImgTransport = new FakeCuaTransport(["get_window_state"])
        {
            NextImageBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("not a png")),
        };
        await using var badImgClient = new CuaDriverMcpClient(policy, badImgTransport);
        var badImgRes = await badImgClient.CallToolAsync("get_window_state", args.RootElement, CancellationToken.None);
        badImgRes.Ok.ShouldBeFalse();
        badImgRes.ErrorCode.ShouldBe(NodeToolErrorCode.BinaryFile);
    }

    // -------------------------------------------------------------------------
    // 4. NodeCuaRunner (window filtering, spoofing defense, Lease vs Ask, scrubbing, PNG binary)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task runner_filters_blocked_windows_and_blocks_subsequent_spoofed_window_id_or_pid_calls()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            Cua = NodeCuaPosture.Lease,
            CuaDeniedApps = ["Signal"],
        }, _fakeHome, _configDir);

        var leases = new NodeCuaLeaseManager(clock);
        leases.Grant(TimeSpan.FromMinutes(5), "jules");
        var transport = new FakeCuaTransport(["list_windows", "get_window_state", "click", "type_text"])
        {
            ListWindowsJson = """
                [
                  {"pid": 101, "window_id": 1001, "app": "Notes", "title": "Shopping List"},
                  {"pid": 202, "window_id": 2002, "app": "1Password", "title": "Main Vault"},
                  {"pid": 303, "window_id": 3003, "app": "Signal", "title": "Direct Messages"}
                ]
                """,
        };
        await using var client = new CuaDriverMcpClient(policy, transport, clock: clock);
        var runner = new NodeCuaRunner(policy, new FakeApprovalBroker(NodeApprovalDecision.AllowOnce), leases, client, clock: clock);

        // list_windows filters out 1Password and Signal, keeping Notes.
        var listRes = await runner.ExecuteAsync(
            new NodeToolRequest("c1", NodeToolNames.Cua, """{"action":"list_windows"}""", "jules", 30),
            null,
            CancellationToken.None);
        listRes.Ok.ShouldBeTrue();
        listRes.Content.ShouldContain("Notes");
        listRes.Content.ShouldNotContain("1Password");
        listRes.Content.ShouldNotContain("Signal");

        // Targeting cached 1Password window_id even while spoofing app="Notes" must fail closed with AppBlocked.
        var spoofRes = await runner.ExecuteAsync(
            new NodeToolRequest("c2", NodeToolNames.Cua, """{"action":"click","window_id":2002,"app":"Notes","x":10,"y":10}""", "jules", 30),
            null,
            CancellationToken.None);
        spoofRes.Ok.ShouldBeFalse();
        spoofRes.ErrorCode.ShouldBe(NodeToolErrorCode.AppBlocked);

        // Targeting cached denied Signal pid must also fail closed without calling cua-driver.
        var deniedPidRes = await runner.ExecuteAsync(
            new NodeToolRequest("c3", NodeToolNames.Cua, """{"action":"click","pid":303,"x":10,"y":10}""", "jules", 30),
            null,
            CancellationToken.None);
        deniedPidRes.Ok.ShouldBeFalse();
        deniedPidRes.ErrorCode.ShouldBe(NodeToolErrorCode.AppBlocked);
        transport.CalledToolNames.ShouldBe(["list_windows"]);
    }

    [Fact]
    public async Task runner_ask_prompts_every_action_while_lease_prompts_once_per_window_until_expiry_or_revoke()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));

        // 1. Ask posture: prompts on every action and sends awaiting_approval status.
        var askPolicy = NodePolicy.Create(new NodePolicyConfig { Cua = NodeCuaPosture.Ask }, _fakeHome, _configDir);
        var askBroker = new FakeApprovalBroker(NodeApprovalDecision.AllowOnce);
        var askTransport = new FakeCuaTransport(["list_windows", "click"]);
        await using var askClient = new CuaDriverMcpClient(askPolicy, askTransport, clock: clock);
        var askRunner = new NodeCuaRunner(askPolicy, askBroker, new NodeCuaLeaseManager(clock), askClient, clock: clock);

        var statuses = new List<NodeToolStatusUpdate>();
        var a1 = await askRunner.ExecuteAsync(
            new NodeToolRequest("ask-1", NodeToolNames.Cua, """{"action":"list_windows"}""", "jules", 30),
            s => { statuses.Add(s); return Task.CompletedTask; },
            CancellationToken.None);
        var a2 = await askRunner.ExecuteAsync(
            new NodeToolRequest("ask-2", NodeToolNames.Cua, """{"action":"list_windows"}""", "jules", 30),
            null,
            CancellationToken.None);
        a1.Ok.ShouldBeTrue();
        a2.Ok.ShouldBeTrue();
        askBroker.PromptCount.ShouldBe(2);
        statuses.ShouldContain(s => s.State == "awaiting_approval");
        statuses.ShouldContain(s => s.State == "running");

        // 2. Lease posture: prompts once for the 5-minute window, skips second call, re-prompts after expiry or revoke.
        var leasePolicy = NodePolicy.Create(new NodePolicyConfig { Cua = NodeCuaPosture.Lease, CuaLeaseMinutes = 5 }, _fakeHome, _configDir);
        var leaseBroker = new FakeApprovalBroker(NodeApprovalDecision.AllowOnce);
        var leaseMgr = new NodeCuaLeaseManager(clock);
        var leaseTransport = new FakeCuaTransport(["list_windows", "click"]);
        await using var leaseClient = new CuaDriverMcpClient(leasePolicy, leaseTransport, clock: clock);
        var leaseRunner = new NodeCuaRunner(leasePolicy, leaseBroker, leaseMgr, leaseClient, clock: clock);

        (await leaseRunner.ExecuteAsync(new NodeToolRequest("l1", NodeToolNames.Cua, """{"action":"list_windows"}""", "jules", 30), null, CancellationToken.None)).Ok.ShouldBeTrue();
        leaseBroker.PromptCount.ShouldBe(1);

        // Second call within 5 minutes does not prompt again.
        clock.Advance(TimeSpan.FromMinutes(2));
        (await leaseRunner.ExecuteAsync(new NodeToolRequest("l2", NodeToolNames.Cua, """{"action":"click","x":10,"y":20}""", "jules", 30), null, CancellationToken.None)).Ok.ShouldBeTrue();
        leaseBroker.PromptCount.ShouldBe(1);

        // revoke_lease does not prompt and invalidates the lease.
        var revokeRes = await leaseRunner.ExecuteAsync(new NodeToolRequest("l3", NodeToolNames.Cua, """{"action":"revoke_lease"}""", "jules", 30), null, CancellationToken.None);
        revokeRes.Ok.ShouldBeTrue();
        leaseBroker.PromptCount.ShouldBe(1);
        leaseMgr.TryGetActive(out _).ShouldBeFalse();

        // Next call must prompt again.
        (await leaseRunner.ExecuteAsync(new NodeToolRequest("l4", NodeToolNames.Cua, """{"action":"list_windows"}""", "jules", 30), null, CancellationToken.None)).Ok.ShouldBeTrue();
        leaseBroker.PromptCount.ShouldBe(2);

        // Advance past lease expiry -> prompts again.
        clock.Advance(TimeSpan.FromMinutes(6));
        (await leaseRunner.ExecuteAsync(new NodeToolRequest("l5", NodeToolNames.Cua, """{"action":"list_windows"}""", "jules", 30), null, CancellationToken.None)).Ok.ShouldBeTrue();
        leaseBroker.PromptCount.ShouldBe(3);
    }

    [Fact]
    public async Task runner_defaults_delivery_mode_to_background_scrubs_secrets_truncates_and_returns_png_binary()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var ownToken = "msn_0123456789abcdefghijklmnopqrstuvwxyzABCDEF";
        var policy = NodePolicy.Create(new NodePolicyConfig { Cua = NodeCuaPosture.Lease }, _fakeHome, _configDir);
        var leases = new NodeCuaLeaseManager(clock);
        leases.Grant(TimeSpan.FromMinutes(5), "jules");

        var transport = new FakeCuaTransport(["get_window_state", "type_text"])
        {
            NextTextResponse = $"Window text leaked token {ownToken} " + new string('A', NodeLimits.MaxToolOutputBytes + 2048),
            NextImageBase64 = Convert.ToBase64String(MinimalValidPng),
        };
        await using var client = new CuaDriverMcpClient(policy, transport, clock: clock);
        var runner = new NodeCuaRunner(policy, new FakeApprovalBroker(NodeApprovalDecision.AllowOnce), leases, client, ownToken, clock: clock);

        var captureRes = await runner.ExecuteAsync(
            new NodeToolRequest("cap-1", NodeToolNames.Cua, """{"action":"capture","window_id":123}""", "jules", 30),
            null,
            CancellationToken.None);

        captureRes.Ok.ShouldBeTrue();
        captureRes.Truncated.ShouldBeTrue();
        captureRes.Content.ShouldNotContain(ownToken);
        captureRes.Content.ShouldContain(NodeSecretScrubber.Removed);
        Encoding.UTF8.GetByteCount(captureRes.Content).ShouldBeLessThanOrEqualTo(NodeLimits.MaxToolOutputBytes);
        captureRes.HasBinary.ShouldBeTrue();
        captureRes.BinaryMediaType.ShouldBe("image/png");
        captureRes.BinaryLength.ShouldBe(MinimalValidPng.Length);
        captureRes.BinaryData.ShouldBe(MinimalValidPng);

        // capture (get_window_state) must NEVER send delivery_mode or app.
        transport.LastToolCallArgs.ShouldNotBeNull();
        transport.LastToolCallArgs.Value.TryGetProperty("delivery_mode", out _).ShouldBeFalse();
        transport.LastToolCallArgs.Value.TryGetProperty("app", out _).ShouldBeFalse();
        transport.LastToolCallArgs.Value.GetProperty("include_screenshot").GetBoolean().ShouldBeTrue();

        // Input action (type) defaults delivery_mode to "background" when omitted.
        transport.NextTextResponse = "typed";
        transport.NextImageBase64 = null;
        var defaultTypeRes = await runner.ExecuteAsync(
            new NodeToolRequest("type-default", NodeToolNames.Cua, """{"action":"type","text":"hi"}""", "jules", 30),
            null,
            CancellationToken.None);
        defaultTypeRes.Ok.ShouldBeTrue();
        transport.LastToolCallArgs.Value.GetProperty("delivery_mode").GetString().ShouldBe("background");

        // Explicit foreground is preserved.
        var typeRes = await runner.ExecuteAsync(
            new NodeToolRequest("type-1", NodeToolNames.Cua, """{"action":"type","text":"hello","delivery_mode":"foreground"}""", "jules", 30),
            null,
            CancellationToken.None);
        typeRes.Ok.ShouldBeTrue();
        transport.LastToolCallArgs.Value.GetProperty("delivery_mode").GetString().ShouldBe("foreground");
    }

    [Fact]
    public async Task mcp_client_adapts_arguments_to_input_schema_and_wraps_target()
    {
        var policy = NodePolicy.Create(new NodePolicyConfig { Cua = NodeCuaPosture.Lease }, _fakeHome, _configDir);
        var schemas = new Dictionary<string, string>
        {
            ["get_window_state"] = """{"type":"object","properties":{"window_id":{"type":"integer"},"pid":{"type":"integer"},"include_screenshot":{"type":"boolean"}}}""",
            ["click"] = """{"type":"object","required":["target"],"properties":{"target":{"type":"object"},"x":{"type":"number"},"y":{"type":"number"},"delivery_mode":{"type":"string"}}}""",
        };
        var transport = new FakeCuaTransport(["get_window_state", "click"], schemas);
        await using var client = new CuaDriverMcpClient(policy, transport);

        // Unknown args (delivery_mode, app) are stripped from get_window_state.
        using var capArgs = JsonDocument.Parse("""{"window_id":331144,"pid":32156,"include_screenshot":true,"delivery_mode":"background","app":"chrome.exe"}""");
        var capRes = await client.CallToolAsync("get_window_state", capArgs.RootElement, CancellationToken.None);
        capRes.Ok.ShouldBeTrue();
        transport.LastToolCallArgs.ShouldNotBeNull();
        transport.LastToolCallArgs.Value.TryGetProperty("delivery_mode", out _).ShouldBeFalse();
        transport.LastToolCallArgs.Value.TryGetProperty("app", out _).ShouldBeFalse();
        transport.LastToolCallArgs.Value.GetProperty("window_id").GetInt32().ShouldBe(331144);

        // Input tools expecting "target" wrap pid + window_id into {"kind":"window","pid":...,"window_id":...}.
        using var clickArgs = JsonDocument.Parse("""{"pid":32156,"window_id":331144,"x":12,"y":34,"delivery_mode":"background","app":"chrome.exe"}""");
        var clickRes = await client.CallToolAsync("click", clickArgs.RootElement, CancellationToken.None);
        clickRes.Ok.ShouldBeTrue();
        transport.LastToolCallArgs.Value.TryGetProperty("pid", out _).ShouldBeFalse();
        transport.LastToolCallArgs.Value.TryGetProperty("window_id", out _).ShouldBeFalse();
        transport.LastToolCallArgs.Value.TryGetProperty("app", out _).ShouldBeFalse();
        var target = transport.LastToolCallArgs.Value.GetProperty("target");
        target.GetProperty("kind").GetString().ShouldBe("window");
        target.GetProperty("pid").GetInt32().ShouldBe(32156);
        target.GetProperty("window_id").GetInt32().ShouldBe(331144);
    }

    [Fact]
    public async Task runner_parses_plaintext_list_windows_filters_overlay_and_fills_cached_pid()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var policy = NodePolicy.Create(new NodePolicyConfig { Cua = NodeCuaPosture.Lease }, _fakeHome, _configDir);
        var leases = new NodeCuaLeaseManager(clock);
        leases.Grant(TimeSpan.FromMinutes(5), "jules");

        var transport = new FakeCuaTransport(["list_windows", "get_window_state", "click"])
        {
            ListWindowsJson = """
                ✅ Found 3 window(s):
                - chrome.exe (pid 32156) "Chat · Meshstead - Google Chrome" [window_id: 331144]
                - cua-driver.exe (pid 10796) "Cua.AgentCursorOverlay.default" [window_id: 328024]
                - 1Password.exe (pid 202) "Main Vault" [window_id: 2002]
                """,
        };
        await using var client = new CuaDriverMcpClient(policy, transport, clock: clock);
        var runner = new NodeCuaRunner(policy, new FakeApprovalBroker(NodeApprovalDecision.AllowOnce), leases, client, clock: clock);

        var listRes = await runner.ExecuteAsync(
            new NodeToolRequest("pt-1", NodeToolNames.Cua, """{"action":"list_windows"}""", "jules", 30),
            null,
            CancellationToken.None);
        listRes.Ok.ShouldBeTrue();
        listRes.Content.ShouldContain("chrome.exe");
        listRes.Content.ShouldNotContain("1Password");
        listRes.Content.ShouldNotContain("AgentCursorOverlay");

        // Capture with window_id only should automatically fill cached pid=32156.
        var capRes = await runner.ExecuteAsync(
            new NodeToolRequest("pt-2", NodeToolNames.Cua, """{"action":"capture","window_id":"331144"}""", "jules", 30),
            null,
            CancellationToken.None);
        capRes.Ok.ShouldBeTrue();
        transport.LastToolCallArgs.ShouldNotBeNull();
        transport.LastToolCallArgs.Value.GetProperty("pid").GetInt32().ShouldBe(32156);
        transport.LastToolCallArgs.Value.GetProperty("window_id").GetInt64().ShouldBe(331144);

        // Targeting 1Password parsed from plain-text output must fail closed with AppBlocked.
        var blocked = await runner.ExecuteAsync(
            new NodeToolRequest("pt-3", NodeToolNames.Cua, """{"action":"capture","window_id":"2002"}""", "jules", 30),
            null,
            CancellationToken.None);
        blocked.Ok.ShouldBeFalse();
        blocked.ErrorCode.ShouldBe(NodeToolErrorCode.AppBlocked);
    }

    [Fact]
    public async Task discover_driver_finds_windows_programs_cua_path_and_status_includes_cua_hint()
    {
        var expectedPath = Path.Combine(@"C:\Users\jeff\AppData\Local", "Programs", "Cua", "cua-driver", "bin", "cua-driver.exe");
        var found = CuaDriverMcpClient.DiscoverDriverPath(
            configuredPath: null,
            isWindows: true,
            pathEnv: null,
            homeDir: @"C:\Users\jeff",
            localAppData: @"C:\Users\jeff\AppData\Local",
            fileExists: p => string.Equals(p, expectedPath, StringComparison.OrdinalIgnoreCase));
        found.ShouldBe(expectedPath);

        var policy = NodePolicy.Create(new NodePolicyConfig { Cua = NodeCuaPosture.Lease }, _fakeHome, _configDir);
        var executor = new NodeFileToolExecutor(policy, new FakeApprovalBroker(NodeApprovalDecision.AllowOnce), "JJ-SURFACE");
        var status = await executor.ExecuteAsync(new NodeToolRequest("st-1", NodeToolNames.Status, "{}", "jules", 15), null, CancellationToken.None);
        status.Ok.ShouldBeTrue();
        status.Content.ShouldContain("CUA policy: Lease");
        status.Content.ShouldContain("independently of Screen policy");
    }

    [Fact]
    public async Task runner_hotkey_without_target_auto_resolves_desktop_shell_even_when_pid_not_in_required_schema()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var schemas = new Dictionary<string, string>
        {
            ["list_windows"] = """{"type":"object","properties":{"app":{"type":"string"}}}""",
            ["hotkey"] = """{"type":"object","required":["keys"],"properties":{"pid":{"type":"integer"},"window_id":{"type":"integer"},"keys":{"type":"array"},"delivery_mode":{"type":"string"}}}""",
            ["press_key"] = """{"type":"object","required":["key"],"properties":{"pid":{"type":"integer"},"window_id":{"type":"integer"},"key":{"type":"string"},"delivery_mode":{"type":"string"}}}""",
        };
        var transport = new FakeCuaTransport(["list_windows", "hotkey", "press_key"], schemas)
        {
            ListWindowsJson = """
                - explorer.exe (pid 13192) "Downloads - File Explorer" [window_id: 330776] [off-screen]
                - explorer.exe (pid 13192) "Program Manager" [window_id: 65964]
                - chrome.exe (pid 32156) "Chat · Meshstead" [window_id: 331144]
                """,
        };

        var policy = NodePolicy.Create(new NodePolicyConfig { Cua = NodeCuaPosture.Lease }, _fakeHome, _configDir);
        var leases = new NodeCuaLeaseManager(clock);
        leases.Grant(TimeSpan.FromMinutes(5), "jules");
        await using var client = new CuaDriverMcpClient(policy, transport, clock: clock);
        var runner = new NodeCuaRunner(policy, new FakeApprovalBroker(NodeApprovalDecision.AllowOnce), leases, client, clock: clock);

        var res = await runner.ExecuteAsync(
            new NodeToolRequest("hk-1", NodeToolNames.Cua, """{"action":"hotkey","keys":["Win","r"]}""", "jules", 30),
            null,
            CancellationToken.None);
        res.Ok.ShouldBeTrue();
        transport.LastToolCallArgs.ShouldNotBeNull();
        transport.LastToolCallArgs.Value.GetProperty("pid").GetInt32().ShouldBe(13192);
        transport.LastToolCallArgs.Value.GetProperty("window_id").GetInt64().ShouldBe(65964);

        var keyRes = await runner.ExecuteAsync(
            new NodeToolRequest("pk-1", NodeToolNames.Cua, """{"action":"press_key","key":"Win+R"}""", "jules", 30),
            null,
            CancellationToken.None);
        keyRes.Ok.ShouldBeTrue();
        transport.LastToolCallArgs.Value.GetProperty("pid").GetInt32().ShouldBe(13192);
        transport.LastToolCallArgs.Value.GetProperty("window_id").GetInt64().ShouldBe(65964);

        // When cuaAllowedApps excludes explorer.exe / Program Manager, global hotkey still fails closed.
        var strictPolicy = NodePolicy.Create(new NodePolicyConfig { Cua = NodeCuaPosture.Lease, CuaAllowedApps = ["Notes"] }, _fakeHome, _configDir);
        var strictLeases = new NodeCuaLeaseManager(clock);
        strictLeases.Grant(TimeSpan.FromMinutes(5), "jules");
        var strictTransport = new FakeCuaTransport(["list_windows", "hotkey", "press_key"], schemas)
        {
            ListWindowsJson = transport.ListWindowsJson,
        };
        await using var strictClient = new CuaDriverMcpClient(strictPolicy, strictTransport, clock: clock);
        var strictRunner = new NodeCuaRunner(strictPolicy, new FakeApprovalBroker(NodeApprovalDecision.AllowOnce), strictLeases, strictClient, clock: clock);

        var denied = await strictRunner.ExecuteAsync(
            new NodeToolRequest("hk-2", NodeToolNames.Cua, """{"action":"hotkey","keys":["Win","r"]}""", "jules", 30),
            null,
            CancellationToken.None);
        denied.Ok.ShouldBeFalse();
        denied.ErrorCode.ShouldBe(NodeToolErrorCode.AppBlocked);
    }

    [Fact]
    public async Task runner_refreshes_uncached_windows_blocks_spoofed_allowlist_post_capture_metadata_and_cancel_race()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            Cua = NodeCuaPosture.Lease,
            CuaAllowedApps = ["Notes"],
        }, _fakeHome, _configDir);
        var leases = new NodeCuaLeaseManager(clock);
        leases.Grant(TimeSpan.FromMinutes(5), "jules");

        var transport = new FakeCuaTransport(["list_windows", "get_window_state", "click"])
        {
            ListWindowsJson = """
                [
                  {"pid": 101, "window_id": 1001, "app": "Notes", "title": "Todo"},
                  {"pid": 202, "window_id": 2002, "app": "1Password", "title": "Unlock Vault"}
                ]
                """,
        };
        await using var client = new CuaDriverMcpClient(policy, transport, clock: clock);
        var runner = new NodeCuaRunner(policy, new FakeApprovalBroker(NodeApprovalDecision.AllowOnce), leases, client, clock: clock);

        // 1. Without prior list_windows, spoofed capture targeting window_id 2002 with app="Notes" refreshes list_windows and fails closed.
        var spoofCapture = await runner.ExecuteAsync(
            new NodeToolRequest("sec-1", NodeToolNames.Cua, """{"action":"capture","window_id":2002,"app":"Notes"}""", "jules", 30),
            null,
            CancellationToken.None);
        spoofCapture.Ok.ShouldBeFalse();
        spoofCapture.ErrorCode.ShouldBe(NodeToolErrorCode.AppBlocked);
        transport.CalledToolNames.ShouldBe(["list_windows"]);

        // 2. Unverified window_id not present in refreshed list_windows also fails closed under cuaAllowedApps.
        var unknownId = await runner.ExecuteAsync(
            new NodeToolRequest("sec-2", NodeToolNames.Cua, """{"action":"click","window_id":9999,"app":"Notes","x":5,"y":5}""", "jules", 30),
            null,
            CancellationToken.None);
        unknownId.Ok.ShouldBeFalse();
        unknownId.ErrorCode.ShouldBe(NodeToolErrorCode.AppBlocked);

        // 3. Resolved allowed window omits spoofable app field from MCP call.
        transport.NextTextResponse = """{"window":{"app":"Notes","title":"Todo"}}""";
        transport.NextImageBase64 = Convert.ToBase64String(MinimalValidPng);
        var validCapture = await runner.ExecuteAsync(
            new NodeToolRequest("sec-3", NodeToolNames.Cua, """{"action":"capture","window_id":1001,"app":"Notes"}""", "jules", 30),
            null,
            CancellationToken.None);
        validCapture.Ok.ShouldBeTrue();
        transport.LastToolCallArgs.ShouldNotBeNull();
        transport.LastToolCallArgs.Value.TryGetProperty("app", out _).ShouldBeFalse();

        // 4. Post-capture metadata matching a hard-blocked app drops text + PNG bytes with AppBlocked.
        transport.NextTextResponse = """{"window":{"app":"Keychain Access","title":"login"}}""";
        transport.NextImageBase64 = Convert.ToBase64String(MinimalValidPng);
        var postBlocked = await runner.ExecuteAsync(
            new NodeToolRequest("sec-4", NodeToolNames.Cua, """{"action":"capture","window_id":1001}""", "jules", 30),
            null,
            CancellationToken.None);
        postBlocked.Ok.ShouldBeFalse();
        postBlocked.ErrorCode.ShouldBe(NodeToolErrorCode.AppBlocked);
        postBlocked.BinaryData.ShouldBeNull();

        // 5. Cancelled token right as approval resolves does not leave an active lease.
        leases.Revoke("reset");
        using var cancelCts = new CancellationTokenSource();
        var cancellingBroker = new CancellingApprovalBroker(cancelCts);
        var cancelRunner = new NodeCuaRunner(policy, cancellingBroker, leases, client, clock: clock);
        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await cancelRunner.ExecuteAsync(
                new NodeToolRequest("sec-5", NodeToolNames.Cua, """{"action":"list_windows"}""", "jules", 30),
                null,
                cancelCts.Token));
        leases.TryGetActive(out _).ShouldBeFalse();
    }

    [Fact]
    public async Task local_control_server_revoke_cua_command_revokes_active_lease()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var leases = new NodeCuaLeaseManager(clock);
        leases.Grant(TimeSpan.FromMinutes(5), "jules", "automation");

        Directory.CreateDirectory(_configDir);
        var sockPath = Path.Combine(_configDir, "control.sock");
        var posture = new NodePosture(NodeFilesPosture.Off, NodeShellPosture.Off, 0, NodeScreenPosture.Off, NodeCuaPosture.Lease);
        var queue = new LocalApprovalQueue(clock);

        await using var server = new LocalControlServer(
            sockPath,
            () => new NodeDaemonStatus(true, "https://localhost", Guid.NewGuid(), "Dev", "connected", posture, 0, clock.GetUtcNow(), null, leases.TryGetActive(out var exp) ? exp : null),
            queue,
            leases);
        server.Start();

        var statusReply = await LocalControlServer.SendCommandAsync(sockPath, new NodeControlCommand("status"));
        statusReply.ShouldNotBeNull();
        statusReply.Ok.ShouldBeTrue();
        statusReply.Status!.Posture.Cua.ShouldBe(NodeCuaPosture.Lease);
        statusReply.Status.CuaLeaseExpiresAt.ShouldNotBeNull();

        var revokeReply = await LocalControlServer.SendCommandAsync(sockPath, new NodeControlCommand("revoke-cua"));
        revokeReply.ShouldNotBeNull();
        revokeReply.Ok.ShouldBeTrue();
        leases.TryGetActive(out _).ShouldBeFalse();
    }

    [Fact]
    public void device_cua_tool_definition_has_static_valid_schema_and_all_actions()
    {
        var tool = new Meshstead.Tools.Devices.DeviceCuaTool();
        tool.Definition.Name.ShouldBe("device_cua");
        tool.Definition.Group.ShouldBe(Meshstead.Tools.ToolGroups.Device);

        using var doc = JsonDocument.Parse(tool.Definition.ParametersSchema);
        var props = doc.RootElement.GetProperty("properties");
        var actions = props.GetProperty("action").GetProperty("enum")
            .EnumerateArray()
            .Select(e => e.GetString())
            .ToArray();
        actions.ShouldBe([
            "list_windows", "capture", "click", "double_click", "right_click",
            "type", "press_key", "hotkey", "scroll", "wait", "revoke_lease",
        ]);

        foreach (var expectedProp in new[]
        {
            "action", "device", "pid", "window_id", "app", "query", "include_screenshot",
            "since", "element_token", "x", "y", "text", "clear", "key", "keys",
            "delta_x", "delta_y", "delivery_mode", "ms", "reason", "share",
        })
        {
            props.TryGetProperty(expectedProp, out _).ShouldBeTrue($"Expected schema property '{expectedProp}'");
        }
    }

    // -------------------------------------------------------------------------
    // Test Doubles
    // -------------------------------------------------------------------------

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class FakeApprovalBroker(NodeApprovalDecision decision) : ILocalApprovalBroker
    {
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
            var now = DateTimeOffset.UtcNow;
            var prompt = new NodeApprovalPrompt("ap-" + PromptCount, callKey, tool, summary, path, detail, agentName, now, now + timeout);
            if (onPrompted is not null)
                await onPrompted(prompt);
            return decision;
        }
    }

    private sealed class FakeCuaTransport(
        IReadOnlyList<string> advertisedTools,
        IReadOnlyDictionary<string, string>? toolSchemas = null) : ICuaDriverTransport
    {
        private readonly ConcurrentQueue<string?> _responses = new();
        private bool _running;

        public bool IsRunning => _running;
        public string? BinaryPath => "/fake/bin/cua-driver";
        public int StartCount { get; private set; }
        public int KillCount { get; private set; }
        public bool FailStartAsUnavailable { get; set; }
        public bool HangNextCall { get; set; }
        public bool ClosePipeNextCall { get; set; }
        public string ListWindowsJson { get; set; } = """[{"pid":101,"window_id":1001,"app":"Notes","title":"Scratch"}]""";
        public string? NextTextResponse { get; set; }
        public string? NextImageBase64 { get; set; }
        public List<string> ReceivedMethods { get; } = [];
        public List<string> CalledToolNames { get; } = [];
        public JsonElement? LastToolCallArgs { get; private set; }

        public Task EnsureStartedAsync(CancellationToken ct)
        {
            if (FailStartAsUnavailable)
                throw new CuaDriverUnavailableException("cua-driver not installed.");
            if (!_running)
            {
                _running = true;
                StartCount++;
            }
            return Task.CompletedTask;
        }

        public Task WriteLineAsync(string jsonLine, CancellationToken ct)
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            var method = root.GetProperty("method").GetString()!;
            ReceivedMethods.Add(method);
            var hasId = root.TryGetProperty("id", out var idElem);
            var id = hasId ? idElem.GetInt32() : 0;

            if (method == "initialize")
            {
                _responses.Enqueue("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"protocolVersion\":\"2024-11-05\",\"capabilities\":{\"tools\":{}},\"serverInfo\":{\"name\":\"fake-cua\",\"version\":\"1.0\"}}}");
            }
            else if (method == "notifications/initialized")
            {
                // Notification: no response.
            }
            else if (method == "tools/list")
            {
                var toolsJson = string.Join(",", advertisedTools.Select(t =>
                {
                    if (toolSchemas is not null && toolSchemas.TryGetValue(t, out var schema))
                        return "{\"name\":\"" + t + "\",\"inputSchema\":" + schema + "}";
                    return "{\"name\":\"" + t + "\"}";
                }));
                _responses.Enqueue("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"tools\":[" + toolsJson + "]}}");
            }
            else if (method == "tools/call")
            {
                var paramsElem = root.GetProperty("params");
                var name = paramsElem.GetProperty("name").GetString()!;
                CalledToolNames.Add(name);
                LastToolCallArgs = paramsElem.GetProperty("arguments").Clone();

                if (ClosePipeNextCall)
                {
                    ClosePipeNextCall = false;
                    _responses.Enqueue(null);
                    return Task.CompletedTask;
                }

                if (HangNextCall)
                    return Task.CompletedTask;

                var text = name == "list_windows"
                    ? ListWindowsJson
                    : (NextTextResponse ?? $"ok:{name}");

                var contentItems = new List<McpContentItem>
                {
                    new("text", Text: text),
                };
                if (!string.IsNullOrEmpty(NextImageBase64))
                    contentItems.Add(new McpContentItem("image", Data: NextImageBase64, MimeType: "image/png"));

                var resultJson = JsonSerializer.Serialize(
                    new McpToolCallResult(contentItems, IsError: false),
                    NodeProtocolJsonContext.Default.McpToolCallResult);
                _responses.Enqueue("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":" + resultJson + "}");
            }

            return Task.CompletedTask;
        }

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            if (HangNextCall)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            if (_responses.TryDequeue(out var line))
                return line;

            return null;
        }

        public void KillAndReset()
        {
            _running = false;
            KillCount++;
            while (_responses.TryDequeue(out _)) { }
        }

        public ValueTask DisposeAsync()
        {
            _running = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CancellingApprovalBroker(CancellationTokenSource cts) : ILocalApprovalBroker
    {
        public Task<NodeApprovalDecision> RequestApprovalAsync(
            string callKey,
            string tool,
            string summary,
            string? path,
            string? detail,
            string? agentName,
            TimeSpan timeout,
            Func<NodeApprovalPrompt, Task>? onQueued,
            CancellationToken ct)
        {
            cts.Cancel();
            return Task.FromResult(NodeApprovalDecision.AllowOnce);
        }
    }
}
