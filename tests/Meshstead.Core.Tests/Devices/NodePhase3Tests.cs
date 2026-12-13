using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Meshstead.Node;
using Meshstead.NodeProtocol;
using Meshstead.Tools;
using Meshstead.Tools.Devices;

namespace Meshstead.Core.Tests.Devices;

/// <summary>
/// Phase 3 unit tests covering:
/// <list type="bullet">
/// <item>Cross-platform background service manifest rendering, escaping, install/status/uninstall (<see cref="NodeServiceManager"/>);</item>
/// <item>OS keychain token custody (<c>secret-tool</c>, macOS <c>security</c>, Windows DPAPI) and automatic <c>0600</c> file fallback (<see cref="NodeKeychain"/> / <see cref="NodeStorage"/>);</item>
/// <item>Opt-in <c>device_screenshot</c> policy (<c>screen: Off</c> default), platform capture detection/invocations, PNG signature validation, size cap, and chunk framing.</item>
/// </list>
/// </summary>
public sealed class NodePhase3Tests : IDisposable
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

    public NodePhase3Tests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "meshstead-node-p3-" + Guid.NewGuid().ToString("N")[..8]);
        _fakeHome = Path.Combine(_tempRoot, "home");
        _configDir = Path.Combine(_fakeHome, ".config", "meshstead-node");
        Directory.CreateDirectory(_fakeHome);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    // -------------------------------------------------------------------------
    // 1. Background Service Manifests & Lifecycle
    // -------------------------------------------------------------------------

    [Fact]
    public void systemd_unit_renders_safely_with_escaping_for_spaces_quotes_and_percent_specifiers()
    {
        var unit = NodeServiceManager.RenderSystemdUnit(
            "/opt/my \"app\" %h/bin/meshstead-node",
            "/var/lib/100%safe/node");

        unit.ShouldContain("[Unit]");
        unit.ShouldContain("[Service]");
        unit.ShouldContain("[Install]");
        unit.ShouldContain("ExecStart=\"/opt/my \\\"app\\\" %%h/bin/meshstead-node\" run");
        unit.ShouldContain("Environment=\"MESHSTEAD_NODE_HOME=/var/lib/100%%safe/node\"");
        unit.ShouldContain("NoNewPrivileges=true");
        unit.ShouldNotContain("PrivateTmp=true");
        unit.ShouldContain("Restart=on-failure");
    }

    [Fact]
    public void launchd_plist_renders_valid_xml_with_escaped_special_characters()
    {
        var plist = NodeServiceManager.RenderLaunchdPlist(
            "/Applications/Mesh & <Node>/meshstead-node",
            "/Users/o'connor",
            "/Users/o'connor/.config/meshstead&node");

        var doc = XDocument.Parse(plist);
        var dict = doc.Root!.Element("dict")!;
        dict.ShouldNotBeNull();

        plist.ShouldContain("<string>dev.meshstead.node</string>");
        plist.ShouldContain("<string>/Applications/Mesh &amp; &lt;Node&gt;/meshstead-node</string>");
        plist.ShouldContain("<string>run</string>");
        plist.ShouldContain("<key>EnvironmentVariables</key>");
        plist.ShouldContain("<string>/Users/o&apos;connor/.config/meshstead&amp;node</string>");
        plist.ShouldContain("<key>RunAtLoad</key>");
        plist.ShouldContain("<key>SuccessfulExit</key>");
    }

    [Fact]
    public void windows_task_xml_renders_valid_xml_with_escaped_paths_and_home_argument()
    {
        var xml = NodeServiceManager.RenderWindowsTaskXml(
            @"C:\Program Files\Mesh & Node\meshstead-node.exe",
            @"C:\Users\A & B\AppData\Roaming\meshstead-node");

        var doc = XDocument.Parse(xml);
        doc.Root!.Name.LocalName.ShouldBe("Task");

        xml.ShouldContain(@"<Command>C:\Program Files\Mesh &amp; Node\meshstead-node.exe</Command>");
        xml.ShouldContain(@"<Arguments>run --home &quot;C:\Users\A &amp; B\AppData\Roaming\meshstead-node&quot;</Arguments>");
        xml.ShouldContain("<LogonTrigger>");
        xml.ShouldContain("<RunLevel>LeastPrivilege</RunLevel>");
        xml.ShouldContain("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>");
    }

    [Theory]
    [InlineData("/usr/bin/meshstead-node\nExecStart=/bin/sh")]
    [InlineData("/usr/bin/meshstead-node\r\nUser=root")]
    [InlineData("/usr/bin/meshstead\0node")]
    public void service_manifest_renderers_reject_control_characters_and_newline_injection(string poisonedPath)
    {
        Should.Throw<ArgumentException>(() => NodeServiceManager.RenderSystemdUnit(poisonedPath));
        Should.Throw<ArgumentException>(() => NodeServiceManager.RenderLaunchdPlist(poisonedPath, _fakeHome));
        Should.Throw<ArgumentException>(() => NodeServiceManager.RenderWindowsTaskXml(poisonedPath));
    }

    [Fact]
    public void systemd_install_status_and_uninstall_execute_expected_lifecycle_commands()
    {
        var calls = new List<string>();
        var active = true;
        var mgr = new NodeServiceManager(
            ServicePlatform.LinuxSystemd,
            homeDir: _fakeHome,
            xdgConfigHome: Path.Combine(_fakeHome, ".config"),
            runner: (bin, args) =>
            {
                calls.Add($"{bin} {string.Join(' ', args)}");
                if (args.Contains("is-active"))
                    return active ? new ServiceCommandResult(0, "active\n", "") : new ServiceCommandResult(3, "inactive\n", "");
                if (args.Contains("is-enabled"))
                    return new ServiceCommandResult(0, "enabled\n", "");
                return new ServiceCommandResult(0, "", "");
            });

        mgr.GetStatus().Installed.ShouldBeFalse();

        var install = mgr.Install("/usr/local/bin/meshstead-node");
        install.Ok.ShouldBeTrue();
        File.Exists(install.ManifestPath!).ShouldBeTrue();
        calls.ShouldContain("systemctl --user daemon-reload");
        calls.ShouldContain("systemctl --user enable --now meshstead-node.service");

        var runningStatus = mgr.GetStatus();
        runningStatus.Installed.ShouldBeTrue();
        runningStatus.Running.ShouldBeTrue();
        runningStatus.Summary.ShouldContain("active");

        active = false;
        var stoppedStatus = mgr.GetStatus();
        stoppedStatus.Installed.ShouldBeTrue();
        stoppedStatus.Running.ShouldBeFalse();

        var uninstall = mgr.Uninstall();
        uninstall.Ok.ShouldBeTrue();
        File.Exists(install.ManifestPath!).ShouldBeFalse();
        calls.ShouldContain("systemctl --user disable --now meshstead-node.service");
    }

    [Fact]
    public void launchd_install_status_and_uninstall_execute_expected_lifecycle_commands()
    {
        var calls = new List<string>();
        var mgr = new NodeServiceManager(
            ServicePlatform.MacOsLaunchd,
            homeDir: _fakeHome,
            runner: (bin, args) =>
            {
                calls.Add($"{bin} {string.Join(' ', args)}");
                if (args.Contains("print"))
                    return new ServiceCommandResult(0, "state = running\npid = 4242\n", "");
                return new ServiceCommandResult(0, "", "");
            },
            uidProvider: () => "502");

        var install = mgr.Install("/opt/homebrew/bin/meshstead-node");
        install.Ok.ShouldBeTrue();
        File.Exists(install.ManifestPath!).ShouldBeTrue();
        calls.Any(c => c.StartsWith("launchctl bootstrap gui/502 ", StringComparison.Ordinal)).ShouldBeTrue();

        var status = mgr.GetStatus();
        status.Installed.ShouldBeTrue();
        status.Running.ShouldBeTrue();

        var uninstall = mgr.Uninstall();
        uninstall.Ok.ShouldBeTrue();
        File.Exists(install.ManifestPath!).ShouldBeFalse();
        calls.Any(c => c.StartsWith("launchctl bootout gui/502 ", StringComparison.Ordinal)).ShouldBeTrue();
    }

    [Fact]
    public void windows_task_install_status_and_uninstall_execute_expected_schtasks_commands()
    {
        var calls = new List<string>();
        var installed = false;
        var mgr = new NodeServiceManager(
            ServicePlatform.WindowsScheduledTask,
            homeDir: _fakeHome,
            runner: (bin, args) =>
            {
                calls.Add($"{bin} {string.Join(' ', args)}");
                if (args.Contains("/Create"))
                {
                    installed = true;
                    return new ServiceCommandResult(0, "SUCCESS", "");
                }
                if (args.Contains("/Delete"))
                {
                    installed = false;
                    return new ServiceCommandResult(0, "SUCCESS", "");
                }
                if (args.Contains("/Query"))
                {
                    return installed
                        ? new ServiceCommandResult(0, "TaskName: \\MeshsteadNode\nStatus: Running\n", "")
                        : new ServiceCommandResult(1, "", "ERROR: The system cannot find the file specified.");
                }
                return new ServiceCommandResult(0, "", "");
            });

        mgr.GetStatus().Installed.ShouldBeFalse();

        var install = mgr.Install(@"C:\Tools\meshstead-node.exe");
        install.Ok.ShouldBeTrue();
        calls.Any(c => c.Contains("/Create /TN MeshsteadNode /XML ", StringComparison.Ordinal)).ShouldBeTrue();
        calls.ShouldContain("schtasks.exe /Run /TN MeshsteadNode");

        var status = mgr.GetStatus();
        status.Installed.ShouldBeTrue();
        status.Running.ShouldBeTrue();

        var uninstall = mgr.Uninstall();
        uninstall.Ok.ShouldBeTrue();
        calls.ShouldContain("schtasks.exe /End /TN MeshsteadNode");
        calls.ShouldContain("schtasks.exe /Delete /TN MeshsteadNode /F");
        mgr.GetStatus().Installed.ShouldBeFalse();
    }

    // -------------------------------------------------------------------------
    // 2. OS Keychain Token Custody & 0600 Fallback
    // -------------------------------------------------------------------------

    [Fact]
    public void keychain_backend_detection_handles_linux_dbus_headless_macos_and_windows()
    {
        NodeKeychain.DetectBackend(false, true, false, false, _ => null).Kind.ShouldBe(NodeKeychainKind.WindowsDpapi);
        NodeKeychain.DetectBackend(true, false, false, false, cmd => cmd == "security" ? "/usr/bin/security" : null)
            .Kind.ShouldBe(NodeKeychainKind.MacOsKeychain);
        NodeKeychain.DetectBackend(false, false, true, true, cmd => cmd == "secret-tool" ? "/usr/bin/secret-tool" : null)
            .Kind.ShouldBe(NodeKeychainKind.LinuxSecretTool);
        // Headless Linux without D-Bus session falls back to None (0600 file).
        NodeKeychain.DetectBackend(false, false, true, false, cmd => cmd == "secret-tool" ? "/usr/bin/secret-tool" : null)
            .Kind.ShouldBe(NodeKeychainKind.None);
    }

    [Fact]
    public void keychain_resolves_xdg_runtime_bus_when_dbus_env_is_unset_for_systemd_user()
    {
        var explicitAddr = NodeKeychain.ResolveDbusSessionAddress(
            "unix:path=/run/user/1000/custom-bus",
            "/run/user/1000",
            _ => false);
        explicitAddr.ShouldBe("unix:path=/run/user/1000/custom-bus");

        var systemdBus = NodeKeychain.ResolveDbusSessionAddress(
            dbusEnv: null,
            xdgRuntimeDir: "/run/user/1000",
            pathExists: p => p == Path.Combine("/run/user/1000", "bus"));
        systemdBus.ShouldBe($"unix:path={Path.Combine("/run/user/1000", "bus")}");

        NodeKeychain.DetectBackend(false, false, true, hasDbusSession: systemdBus is not null, cmd => cmd == "secret-tool" ? "/usr/bin/secret-tool" : null)
            .Kind.ShouldBe(NodeKeychainKind.LinuxSecretTool);

        var headless = NodeKeychain.ResolveDbusSessionAddress(
            dbusEnv: null,
            xdgRuntimeDir: "/run/user/1000",
            pathExists: _ => false);
        headless.ShouldBeNull();
    }

    [Fact]
    public void strip_hard_blocked_removes_node_env_while_preserving_display_and_dbus()
    {
        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["DISPLAY"] = ":0",
            ["WAYLAND_DISPLAY"] = "wayland-0",
            ["XDG_RUNTIME_DIR"] = "/run/user/1000",
            ["DBUS_SESSION_BUS_ADDRESS"] = "unix:path=/run/user/1000/bus",
            ["MESHSTEAD_NODE_TOKEN"] = "msn_secret_1234567890",
            ["MESHSTEAD_NODE_HOME"] = "/home/alex/.config/meshstead-node",
            ["MESHSTEAD_NODE_DISABLE_KEYCHAIN"] = "1",
        };

        NodeEnvironmentFilter.StripHardBlocked(env);

        env.ShouldContainKey("DISPLAY");
        env.ShouldContainKey("WAYLAND_DISPLAY");
        env.ShouldContainKey("XDG_RUNTIME_DIR");
        env.ShouldContainKey("DBUS_SESSION_BUS_ADDRESS");
        env.ShouldNotContainKey("MESHSTEAD_NODE_TOKEN");
        env.ShouldNotContainKey("MESHSTEAD_NODE_HOME");
        env.ShouldNotContainKey("MESHSTEAD_NODE_DISABLE_KEYCHAIN");
    }

    [Fact]
    public void keychain_store_specs_pass_secret_on_stdin_and_never_in_argv()
    {
        const string secret = "msn_superSecretTokenValue_0123456789ABCDEF";
        const string account = "device-0123456789abcdef0123456789abcdef";

        var linuxSpec = NodeKeychain.BuildStoreSpec(NodeKeychainKind.LinuxSecretTool, "/usr/bin/secret-tool", account, secret);
        linuxSpec.ShouldNotBeNull();
        linuxSpec.Arguments.ShouldNotContain(a => a.Contains(secret, StringComparison.Ordinal));
        linuxSpec.Stdin.ShouldBe(secret);

        var macSpec = NodeKeychain.BuildStoreSpec(NodeKeychainKind.MacOsKeychain, "/usr/bin/security", account, secret);
        macSpec.ShouldNotBeNull();
        macSpec.Arguments.ShouldBe(["-i"]);
        macSpec.Arguments.ShouldNotContain(a => a.Contains(secret, StringComparison.Ordinal));
        macSpec.Stdin.ShouldNotBeNull();
        macSpec.Stdin.ShouldContain($"add-generic-password -U -a {account} -s meshstead-node -w {secret}");
    }

    [Fact]
    public void node_storage_uses_keychain_without_writing_raw_token_to_disk_and_clears_on_delete()
    {
        var vault = new Dictionary<string, string>(StringComparer.Ordinal);
        var keychain = new NodeKeychain(
            NodeKeychainKind.LinuxSecretTool,
            "/usr/bin/secret-tool",
            (_, args, stdin) =>
            {
                var action = args[0];
                var account = args[^1];
                if (action == "store")
                {
                    vault[account] = stdin ?? "";
                    return new KeychainCommandResult(0, "", "");
                }
                if (action == "lookup")
                {
                    return vault.TryGetValue(account, out var val)
                        ? new KeychainCommandResult(0, val + "\n", "")
                        : new KeychainCommandResult(1, "", "not found");
                }
                if (action == "clear")
                {
                    vault.Remove(account);
                    return new KeychainCommandResult(0, "", "");
                }
                return new KeychainCommandResult(1, "", "unknown");
            });

        var storage = new NodeStorage(_configDir, _fakeHome, keychain);
        const string rawToken = "msn_KeychainCustodyToken_1234567890abcdef";
        var deviceId = Guid.NewGuid();
        var creds = new NodeCredentials("https://mesh.local", "/hubs/node", deviceId, "Workstation", rawToken, "msn_Keychain", DateTimeOffset.UtcNow);

        storage.SaveCredentials(creds);
        storage.LastTokenStorage.ShouldBe("keychain");

        // Plaintext token MUST NOT appear in credentials.json on disk.
        var onDisk = File.ReadAllText(storage.CredentialsPath);
        onDisk.ShouldNotContain(rawToken);
        onDisk.ShouldContain("\"tokenStorage\": \"keychain\"");

        var loaded = storage.LoadCredentials(out var err);
        err.ShouldBeNull();
        loaded.ShouldNotBeNull();
        loaded.Token.ShouldBe(rawToken);
        loaded.TokenStorage.ShouldBe("keychain");

        storage.DeleteCredentials(out var delErr).ShouldBeTrue();
        delErr.ShouldBeNull();
        File.Exists(storage.CredentialsPath).ShouldBeFalse();
        vault.ShouldBeEmpty();
    }

    [Fact]
    public void node_storage_falls_back_automatically_to_0600_file_when_keychain_daemon_fails()
    {
        var failingKeychain = new NodeKeychain(
            NodeKeychainKind.LinuxSecretTool,
            "/usr/bin/secret-tool",
            (_, _, _) => new KeychainCommandResult(1, "", "Cannot autolaunch D-Bus without X11 $DISPLAY"));

        var storage = new NodeStorage(_configDir, _fakeHome, failingKeychain);
        const string rawToken = "msn_HeadlessFallbackToken_1234567890abcdef";
        var creds = new NodeCredentials("https://mesh.local", "/hubs/node", Guid.NewGuid(), "HeadlessBox", rawToken, "msn_Headless", DateTimeOffset.UtcNow);

        storage.SaveCredentials(creds);
        storage.LastTokenStorage.ShouldBe("file");

        var onDisk = File.ReadAllText(storage.CredentialsPath);
        onDisk.ShouldContain(rawToken);
        onDisk.ShouldContain("\"tokenStorage\": \"file\"");
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(storage.CredentialsPath).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var loaded = storage.LoadCredentials(out var err);
        err.ShouldBeNull();
        loaded.ShouldNotBeNull();
        loaded.Token.ShouldBe(rawToken);
        loaded.TokenStorage.ShouldBe("file");
    }

    [Fact]
    public void node_storage_round_trips_dpapi_inline_protected_token_without_plaintext_on_disk()
    {
        var fakeDpapi = new FakeDpapiKeychain();
        var storage = new NodeStorage(_configDir, _fakeHome, fakeDpapi);
        const string rawToken = "msn_WindowsDpapiToken_1234567890abcdef";
        var creds = new NodeCredentials("https://mesh.local", "/hubs/node", Guid.NewGuid(), "WinLaptop", rawToken, "msn_WindowsD", DateTimeOffset.UtcNow);

        storage.SaveCredentials(creds);
        storage.LastTokenStorage.ShouldBe("dpapi");

        var onDisk = File.ReadAllText(storage.CredentialsPath);
        onDisk.ShouldNotContain(rawToken);
        onDisk.ShouldContain("\"tokenStorage\": \"dpapi\"");
        onDisk.ShouldContain("\"protectedToken\":");

        var loaded = storage.LoadCredentials(out var err);
        err.ShouldBeNull();
        loaded.ShouldNotBeNull();
        loaded.Token.ShouldBe(rawToken);
        loaded.TokenStorage.ShouldBe("dpapi");
    }

    // -------------------------------------------------------------------------
    // 3. Opt-In device_screenshot Policy, Capture Backends & Chunk Framing
    // -------------------------------------------------------------------------

    [Fact]
    public void screen_policy_defaults_to_off_and_evaluates_off_ask_allow()
    {
        var defaultConfig = new NodePolicyConfig();
        defaultConfig.Screen.ShouldBe(NodeScreenPosture.Off);

        var offPolicy = NodePolicy.Create(defaultConfig, _fakeHome, _configDir);
        offPolicy.ScreenPosture.ShouldBe(NodeScreenPosture.Off);
        offPolicy.ToPosture().Screen.ShouldBe(NodeScreenPosture.Off);
        offPolicy.EvaluateScreen().Decision.ShouldBe(PolicyDecision.Deny);

        NodePolicy.FailClosed(_fakeHome, _configDir).ScreenPosture.ShouldBe(NodeScreenPosture.Off);

        var askPolicy = NodePolicy.Create(new NodePolicyConfig { Screen = NodeScreenPosture.Ask }, _fakeHome, _configDir);
        askPolicy.EvaluateScreen().Decision.ShouldBe(PolicyDecision.Ask);

        var allowPolicy = NodePolicy.Create(new NodePolicyConfig { Screen = NodeScreenPosture.Allow }, _fakeHome, _configDir);
        allowPolicy.EvaluateScreen().Decision.ShouldBe(PolicyDecision.Allow);
    }

    [Fact]
    public void screenshot_backend_detection_and_invocations_cover_macos_linux_and_windows()
    {
        NodeScreenshotRunner.DetectBackend(true, false, false, false, false, false, c => c == "screencapture" ? "/usr/sbin/screencapture" : null)
            .ShouldBe(ScreenshotBackend.MacScreencapture);
        NodeScreenshotRunner.DetectBackend(false, false, true, false, hasWayland: true, hasX11: false, c => c == "grim" ? "/usr/bin/grim" : null)
            .ShouldBe(ScreenshotBackend.LinuxGrim);
        NodeScreenshotRunner.DetectBackend(false, false, true, false, hasWayland: false, hasX11: true, c => c == "scrot" ? "/usr/bin/scrot" : null)
            .ShouldBe(ScreenshotBackend.LinuxScrot);
        NodeScreenshotRunner.DetectBackend(false, false, true, false, hasWayland: false, hasX11: true, c => c == "gnome-screenshot" ? "/usr/bin/gnome-screenshot" : null)
            .ShouldBe(ScreenshotBackend.LinuxGnomeScreenshot);
        NodeScreenshotRunner.DetectBackend(false, true, false, false, false, false, c => c == "powershell.exe" ? @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe" : null)
            .ShouldBe(ScreenshotBackend.WindowsPowerShell);
        NodeScreenshotRunner.DetectBackend(false, false, true, false, false, false, _ => null)
            .ShouldBe(ScreenshotBackend.None);

        var mac = NodeScreenshotRunner.BuildInvocation(ScreenshotBackend.MacScreencapture, display: 2, "/tmp/cap.png", _ => "/usr/sbin/screencapture");
        mac.ShouldNotBeNull();
        mac.Arguments.ShouldBe(["-x", "-t", "png", "-D", "2", "/tmp/cap.png"]);

        var grim = NodeScreenshotRunner.BuildInvocation(ScreenshotBackend.LinuxGrim, null, "/tmp/cap.png", _ => "/usr/bin/grim");
        grim.ShouldNotBeNull();
        grim.Arguments.ShouldBe(["-t", "png", "/tmp/cap.png"]);

        var scrot = NodeScreenshotRunner.BuildInvocation(ScreenshotBackend.LinuxScrot, null, "/tmp/cap.png", _ => "/usr/bin/scrot");
        scrot.ShouldNotBeNull();
        scrot.Arguments.ShouldBe(["/tmp/cap.png"]);

        var ps = NodeScreenshotRunner.BuildInvocation(ScreenshotBackend.WindowsPowerShell, display: 1, "", _ => "powershell.exe");
        ps.ShouldNotBeNull();
        ps.OutputsBase64ToStdout.ShouldBeTrue();
        ps.Arguments.ShouldContain("-EncodedCommand");
        var decodedPs = Encoding.Unicode.GetString(Convert.FromBase64String(ps.Arguments[^1]));
        decodedPs.ShouldContain("CopyFromScreen");
        decodedPs.ShouldContain("ImageFormat]::Png");
    }

    [Fact]
    public async Task screenshot_runner_enforces_screen_off_ask_approval_png_magic_bytes_and_size_cap()
    {
        var captureCalled = false;

        // 1. screen: Off must refuse immediately without calling capture.
        var offPolicy = NodePolicy.Create(new NodePolicyConfig { Screen = NodeScreenPosture.Off }, _fakeHome, _configDir);
        var offExec = new NodeFileToolExecutor(offPolicy, new LocalApprovalQueue(), "DevBox", screenshotCapture: (_, _) =>
        {
            captureCalled = true;
            return Task.FromResult(new ScreenshotCaptureResult(true, MinimalValidPng));
        });
        var offRes = await offExec.ExecuteAsync(new NodeToolRequest("s-off", NodeToolNames.Screenshot, "{}", "jules", 30), null, CancellationToken.None);
        offRes.Ok.ShouldBeFalse();
        offRes.ErrorCode.ShouldBe(NodeToolErrorCode.PolicyOff);
        captureCalled.ShouldBeFalse();

        // 2. screen: Allow with non-PNG bytes must fail magic-byte validation.
        var allowPolicy = NodePolicy.Create(new NodePolicyConfig { Screen = NodeScreenPosture.Allow }, _fakeHome, _configDir);
        var badExec = new NodeFileToolExecutor(allowPolicy, new LocalApprovalQueue(), "DevBox", screenshotCapture: (_, _) =>
            Task.FromResult(new ScreenshotCaptureResult(true, Encoding.UTF8.GetBytes("<html>not a png</html>"))));
        var badRes = await badExec.ExecuteAsync(new NodeToolRequest("s-bad", NodeToolNames.Screenshot, "{}", "jules", 30), null, CancellationToken.None);
        badRes.Ok.ShouldBeFalse();
        badRes.ErrorCode.ShouldBe(NodeToolErrorCode.BinaryFile);

        // 3. screen: Allow with oversized bytes (> 10 MiB) must fail with TooLarge.
        var huge = new byte[NodeLimits.MaxScreenshotBytes + 1];
        Array.Copy(MinimalValidPng, huge, MinimalValidPng.Length);
        var hugeExec = new NodeFileToolExecutor(allowPolicy, new LocalApprovalQueue(), "DevBox", screenshotCapture: (_, _) =>
            Task.FromResult(new ScreenshotCaptureResult(true, huge)));
        var hugeRes = await hugeExec.ExecuteAsync(new NodeToolRequest("s-big", NodeToolNames.Screenshot, "{}", "jules", 30), null, CancellationToken.None);
        hugeRes.Ok.ShouldBeFalse();
        hugeRes.ErrorCode.ShouldBe(NodeToolErrorCode.TooLarge);

        // 4. screen: Ask prompts locally and succeeds on AllowOnce.
        var askPolicy = NodePolicy.Create(new NodePolicyConfig { Screen = NodeScreenPosture.Ask }, _fakeHome, _configDir);
        var queue = new LocalApprovalQueue();
        var states = new List<string>();
        var askExec = new NodeFileToolExecutor(askPolicy, queue, "DevBox",
            onLocalPrompt: prompt => queue.TryResolve(prompt.ApprovalId, NodeApprovalDecision.AllowOnce),
            screenshotCapture: (_, _) => Task.FromResult(new ScreenshotCaptureResult(true, MinimalValidPng)));
        var okRes = await askExec.ExecuteAsync(
            new NodeToolRequest("s-ok", NodeToolNames.Screenshot, """{"display":1}""", "jules", 30),
            status =>
            {
                states.Add(status.State);
                return Task.CompletedTask;
            },
            CancellationToken.None);
        okRes.Ok.ShouldBeTrue();
        okRes.HasBinary.ShouldBeTrue();
        okRes.BinaryMediaType.ShouldBe("image/png");
        okRes.BinaryLength.ShouldBe(MinimalValidPng.Length);
        okRes.BinaryData.ShouldBe(MinimalValidPng);
        states.ShouldContain("awaiting_approval");
        states.ShouldContain("running");
    }

    [Fact]
    public void device_screenshot_tool_definition_and_max_chunk_frame_stay_within_protocol_limits()
    {
        var tool = new DeviceScreenshotTool();
        tool.Definition.Name.ShouldBe("device_screenshot");
        tool.Definition.Group.ShouldBe(ToolGroups.Device);
        tool.Definition.Effect.ShouldBe(ToolEffect.Write);

        using var doc = JsonDocument.Parse(tool.Definition.ParametersSchema);
        var props = doc.RootElement.GetProperty("properties");
        props.TryGetProperty("display", out _).ShouldBeTrue();
        props.TryGetProperty("title", out _).ShouldBeTrue();
        props.TryGetProperty("device", out _).ShouldBeTrue();

        // A full MaxBinaryChunkRawBytes (256 KiB) chunk must fit comfortably under MaxHubFrameBytes (512 KiB).
        var fullChunk = new byte[NodeLimits.MaxBinaryChunkRawBytes];
        Array.Copy(MinimalValidPng, fullChunk, MinimalValidPng.Length);
        var encoded = SignalRFraming.EncodeToolChunk(new NodeToolChunk(
            "turn:call1",
            0,
            2,
            Convert.ToBase64String(fullChunk),
            "image/png"));
        encoded.Length.ShouldBeLessThan(NodeLimits.MaxHubFrameBytes);
    }

    private sealed class FakeDpapiKeychain : INodeKeychain
    {
        public NodeKeychainKind Kind => NodeKeychainKind.WindowsDpapi;
        public string StorageLabel => "dpapi";

        public bool TryStore(string account, string secret, out string? inlineProtectedBlob, out string? error)
        {
            error = null;
            var bytes = Encoding.UTF8.GetBytes($"DPAPI:{account}:{secret}");
            inlineProtectedBlob = Convert.ToBase64String(bytes);
            return true;
        }

        public bool TryLoad(string account, string? inlineProtectedBlob, out string? secret, out string? error)
        {
            secret = null;
            error = null;
            if (string.IsNullOrWhiteSpace(inlineProtectedBlob))
            {
                error = "missing blob";
                return false;
            }
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(inlineProtectedBlob));
            var prefix = $"DPAPI:{account}:";
            if (!text.StartsWith(prefix, StringComparison.Ordinal))
            {
                error = "account mismatch";
                return false;
            }
            secret = text[prefix.Length..];
            return true;
        }

        public bool TryDelete(string account, out string? error)
        {
            error = null;
            return true;
        }
    }
}
