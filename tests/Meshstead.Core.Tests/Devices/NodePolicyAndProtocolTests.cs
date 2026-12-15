using System.Text;
using Meshstead.Devices;
using Meshstead.Node;
using Meshstead.NodeProtocol;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Subagents;

namespace Meshstead.Core.Tests.Devices;

public sealed class NodePolicyAndProtocolTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _fakeHome;
    private readonly string _projectDir;
    private readonly string _configDir;

    public NodePolicyAndProtocolTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "meshstead-node-tests-" + Guid.NewGuid().ToString("N")[..8]);
        _fakeHome = Path.Combine(_tempRoot, "home");
        _projectDir = Path.Combine(_fakeHome, "src", "my-app");
        _configDir = Path.Combine(_fakeHome, ".config", "meshstead-node");
        Directory.CreateDirectory(_projectDir);
        Directory.CreateDirectory(_configDir);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(_configDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void policy_rejects_filesystem_root_home_and_home_ancestors_as_allowed_roots()
    {
        NodePolicy.TryValidateAllowedRoot("/", _fakeHome, out _, out _).ShouldBeFalse();
        NodePolicy.TryValidateAllowedRoot("~", _fakeHome, out _, out _).ShouldBeFalse();
        NodePolicy.TryValidateAllowedRoot(_fakeHome, _fakeHome, out _, out _).ShouldBeFalse();
        NodePolicy.TryValidateAllowedRoot(_tempRoot, _fakeHome, out _, out _).ShouldBeFalse();

        NodePolicy.TryValidateAllowedRoot(_projectDir, _fakeHome, out var canonical, out _).ShouldBeTrue();
        canonical.ShouldBe(NodePolicy.CanonicalizePath(_projectDir, _fakeHome));
    }

    [Theory]
    [InlineData(".ssh/id_ed25519")]
    [InlineData(".gnupg/secring.gpg")]
    [InlineData(".aws/credentials")]
    [InlineData(".kube/config")]
    [InlineData(".docker/config.json")]
    [InlineData(".config/gh/hosts.yml")]
    [InlineData(".config/gcloud/credentials.db")]
    [InlineData(".azure/accessTokens.json")]
    [InlineData(".config/meshstead-node/credentials.json")]
    [InlineData(".config/meshstead-node/policy.json")]
    [InlineData("src/my-app/.env")]
    [InlineData("src/my-app/.env.local")]
    [InlineData("src/my-app/.envrc")]
    [InlineData("src/my-app/.netrc")]
    [InlineData("src/my-app/.npmrc")]
    [InlineData("src/my-app/.pypirc")]
    public void policy_hard_blocks_credentials_and_env_files_even_with_allow_in_roots(string relPath)
    {
        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            Files = NodeFilesPosture.AllowInRoots,
            AllowInRoots = [_projectDir],
        }, _fakeHome, _configDir);

        var target = Path.Combine(_fakeHome, relPath);
        policy.EvaluateFile(target, NodeFileOp.Read).Decision.ShouldBe(PolicyDecision.Deny);
        policy.EvaluateFile(target, NodeFileOp.Write).Decision.ShouldBe(PolicyDecision.Deny);
    }

    [Theory]
    [InlineData("src/my-app/.git/hooks/pre-commit")]
    [InlineData("src/my-app/.git/config")]
    [InlineData("src/my-app/.vscode/tasks.json")]
    [InlineData(".bashrc")]
    [InlineData(".zshrc")]
    [InlineData(".config/systemd/user/evil.service")]
    [InlineData("Library/LaunchAgents/com.evil.plist")]
    public void policy_blocks_writes_to_hooks_and_persistence_paths_even_in_allowed_roots(string relPath)
    {
        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            Files = NodeFilesPosture.AllowInRoots,
            AllowInRoots = [_projectDir],
        }, _fakeHome, _configDir);

        var target = Path.Combine(_fakeHome, relPath);
        policy.EvaluateFile(target, NodeFileOp.Write).Decision.ShouldBe(PolicyDecision.Deny);
        policy.EvaluateFile(target, NodeFileOp.Read).Decision.ShouldBe(PolicyDecision.Ask);
    }

    [Fact]
    public void policy_blocks_symlink_escape_and_safe_file_opener_refuses_symlinks_with_o_nofollow()
    {
        if (OperatingSystem.IsWindows()) return;

        var sshDir = Path.Combine(_fakeHome, ".ssh");
        Directory.CreateDirectory(sshDir);
        var sshKey = Path.Combine(sshDir, "id_ed25519");
        File.WriteAllText(sshKey, "-----BEGIN OPENSSH PRIVATE KEY-----\nSECRET\n-----END OPENSSH PRIVATE KEY-----");

        var escapeLink = Path.Combine(_projectDir, "totally-innocent.txt");
        File.CreateSymbolicLink(escapeLink, sshKey);

        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            Files = NodeFilesPosture.AllowInRoots,
            AllowInRoots = [_projectDir],
        }, _fakeHome, _configDir);

        // Symlink inside AllowInRoots pointing into ~/.ssh is canonicalized and hard-denied.
        policy.EvaluateFile(escapeLink, NodeFileOp.Read).Decision.ShouldBe(PolicyDecision.Deny);

        // Even a symlink pointing to an allowed file inside the root is refused by O_NOFOLLOW at open time.
        var normalFile = Path.Combine(_projectDir, "readme.txt");
        File.WriteAllText(normalFile, "hello");
        var localLink = Path.Combine(_projectDir, "readme-link.txt");
        File.CreateSymbolicLink(localLink, normalFile);

        Should.Throw<UnauthorizedAccessException>(() => SafeFileOpener.OpenReadNoFollow(localLink));
        Should.Throw<UnauthorizedAccessException>(() => SafeFileOpener.OpenWriteNoFollow(localLink));

        // Regular file opens cleanly.
        using var fs = SafeFileOpener.OpenReadNoFollow(normalFile);
        fs.Length.ShouldBe(5);
    }

    [Fact]
    public void config_permissions_fail_closed_when_group_or_world_readable()
    {
        if (OperatingSystem.IsWindows()) return;

        var policyPath = Path.Combine(_configDir, "policy.json");
        File.WriteAllText(policyPath, """{"files":"AllowInRoots"}""");
        File.SetUnixFileMode(policyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);

        NodePolicy.CheckConfigPermissions(policyPath, _configDir).ShouldNotBeNull();

        var storage = new NodeStorage(_configDir, _fakeHome);
        var loaded = storage.LoadImmutablePolicy(out var warning);
        warning.ShouldNotBeNull();
        loaded.FilesPosture.ShouldBe(NodeFilesPosture.Off);
        loaded.ShellPosture.ShouldBe(NodeShellPosture.Off);

        File.SetUnixFileMode(policyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        NodePolicy.CheckConfigPermissions(policyPath, _configDir).ShouldBeNull();
    }

    [Fact]
    public void signalr_framing_splits_record_separated_frames_and_round_trips_messages()
    {
        var hello = new NodeHello(1, "0.1.0", "Linux", "Arm64", "devbox", new NodePosture(NodeFilesPosture.Ask, NodeShellPosture.Off, 1), NodeToolNames.Phase1All);
        var f1 = SignalRFraming.EncodeHello(hello);
        var f2 = SignalRFraming.EncodeToolStatus(new NodeToolStatusUpdate("t1:c1", "awaiting_approval", "Read file", "abc12345"));
        var f3 = SignalRFraming.EncodeToolResult(new NodeToolResponse("t1:c1", true, "ok"));

        var combined = new byte[f1.Length + f2.Length + f3.Length - 2];
        Buffer.BlockCopy(f1, 0, combined, 0, f1.Length);
        Buffer.BlockCopy(f2, 0, combined, f1.Length, f2.Length);
        Buffer.BlockCopy(f3, 0, combined, f1.Length + f2.Length, f3.Length - 2);

        var frames = SignalRFraming.SplitFrames(combined, out var remainder);
        frames.Count.ShouldBe(2);
        remainder.Length.ShouldBe(f3.Length - 2);

        var env1 = SignalRFraming.ParseEnvelope(frames[0]);
        env1.ShouldNotBeNull();
        env1.Target.ShouldBe(NodeHubMethods.Hello);
        SignalRFraming.TryReadFirstArg(env1, NodeProtocolJsonContext.Default.NodeHello, out var parsedHello).ShouldBeTrue();
        parsedHello!.Hostname.ShouldBe("devbox");
    }

    [Fact]
    public void secret_scrubber_and_core_key_shapes_redact_msn_tokens()
    {
        var (rawToken, _, hash) = NodeCrypto.GenerateDeviceToken();
        NodeCrypto.LooksLikeNodeToken(rawToken).ShouldBeTrue();
        NodeCrypto.Verify(rawToken, hash).ShouldBeTrue();
        NodeCrypto.Verify(rawToken + "x", hash).ShouldBeFalse();

        var sample = $"leaked token: {rawToken} end";
        NodeSecretScrubber.Scrub(sample).ShouldNotContain(rawToken);
        NodeSecretScrubber.Scrub(sample).ShouldContain(NodeSecretScrubber.Removed);

        KeyShapes.LooksLikeAKey(sample).ShouldBeTrue();
        var masked = KeyShapes.Mask(sample, out var count);
        count.ShouldBeGreaterThan(0);
        masked.ShouldNotContain(rawToken);
        masked.ShouldContain(SecretForms.Removed);
    }

    [Fact]
    public void wall1_node_access_blocks_shared_rooms_unattended_turns_subagents_and_org_killswitch()
    {
        var orgId = Guid.NewGuid();
        var speakerId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        var roomId = Guid.NewGuid();

        var org = new Organization { Id = orgId, Name = "Org", AllowPersonalDevices = true };
        var speaker = new Person { Id = speakerId, OrgId = orgId, DisplayName = "Alex", Role = OrgRole.Member };
        var privateRoom = new Room { Id = roomId, OrgId = orgId, Kind = RoomKind.Private, People = [speakerId] };
        var sharedRoom = new Room { Id = roomId, OrgId = orgId, Kind = RoomKind.Shared, People = [speakerId, otherId] };
        var device = new UserDevice { Id = Guid.NewGuid(), OrgId = orgId, PersonId = speakerId, Name = "Laptop" };

        var ctx = new TurnContext(
            new OrgId(orgId),
            new RoomId(roomId),
            new ThreadId(Guid.NewGuid()),
            new PersonId(speakerId),
            new HashSet<PersonId> { new(speakerId) },
            new AgentId("jules"),
            ActingAgent: null,
            InitiatedBy: [Initiators.Person(new PersonId(speakerId))],
            Turn: new TurnId(Guid.NewGuid()));

        // Happy path: direct 1-on-1 private turn by active speaker.
        NodeAccess.IsEligibleTurn(ctx, privateRoom, speaker, org, device: device).ShouldBeTrue();

        // Shared room blocked.
        NodeAccess.IsEligibleTurn(ctx, sharedRoom, speaker, org, device: device).ShouldBeFalse();

        // Multi-person audience blocked.
        var multiAudience = ctx with { Audience = new HashSet<PersonId> { new(speakerId), new(otherId) } };
        NodeAccess.IsEligibleTurn(multiAudience, privateRoom, speaker, org, device: device).ShouldBeFalse();

        // Interactive subagent loophole blocked even when InitiatedBy still holds only [Person(speaker)].
        NodeAccess.IsEligibleTurn(ctx, privateRoom, speaker, org, parentSubagentRunId: Guid.NewGuid(), delegationDepth: 1, device: device).ShouldBeFalse();
        NodeAccess.IsEligibleTurn(ctx, privateRoom, speaker, org, parentSubagentRunId: null, delegationDepth: 1, device: device).ShouldBeFalse();

        // Unattended initiators blocked (Job, BoardCard, Agent, Process).
        var jobCtx = ctx with { InitiatedBy = [Initiators.Job(Guid.NewGuid())] };
        NodeAccess.IsEligibleTurn(jobCtx, privateRoom, speaker, org, device: device).ShouldBeFalse();

        // Disabled speaker blocked.
        var disabledSpeaker = new Person { Id = speakerId, OrgId = orgId, Role = OrgRole.Member, DisabledAt = DateTimeOffset.UtcNow };
        NodeAccess.IsEligibleTurn(ctx, privateRoom, disabledSpeaker, org, device: device).ShouldBeFalse();

        // Revoked device blocked.
        var revokedDevice = new UserDevice { Id = device.Id, OrgId = orgId, PersonId = speakerId, RevokedAt = DateTimeOffset.UtcNow };
        NodeAccess.IsEligibleTurn(ctx, privateRoom, speaker, org, device: revokedDevice).ShouldBeFalse();

        // Org kill-switch blocked.
        var disabledOrg = new Organization { Id = orgId, AllowPersonalDevices = false };
        NodeAccess.IsEligibleTurn(ctx, privateRoom, speaker, disabledOrg, device: device).ShouldBeFalse();

        // SubagentDelegationPolicy strips all device_* tools unconditionally.
        var intersected = SubagentDelegationPolicy.IntersectTools(
            ["read_file", "device_status", "device_read_file", "device_write_file"],
            ["read_file", "device_status", "device_read_file", "device_write_file"],
            requestedTools: null,
            nextDepth: 1,
            maxDepth: 2);
        intersected.ShouldBe(["read_file"]);
    }

    [Fact]
    public async Task file_tool_executor_handles_list_read_edit_write_and_local_ask_approval()
    {
        var sampleFile = Path.Combine(_projectDir, "notes.txt");
        File.WriteAllText(sampleFile, "line 1\nline 2\nline 3\n");

        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            Files = NodeFilesPosture.AllowInRoots,
            AllowInRoots = [_projectDir],
        }, _fakeHome, _configDir);

        var queue = new LocalApprovalQueue();
        var executor = new NodeFileToolExecutor(policy, queue, "Dev Laptop");

        var statusRes = await executor.ExecuteAsync(new NodeToolRequest("k0", NodeToolNames.Status, "{}", "jules", 30), null, CancellationToken.None);
        statusRes.Ok.ShouldBeTrue();
        statusRes.Content.ShouldContain("Dev Laptop");
        statusRes.Content.ShouldContain("AllowInRoots");

        var listRes = await executor.ExecuteAsync(new NodeToolRequest("k1", NodeToolNames.ListFiles, "{}", "jules", 30), null, CancellationToken.None);
        listRes.Ok.ShouldBeTrue();
        listRes.Content.ShouldContain("notes.txt");

        var readRes = await executor.ExecuteAsync(new NodeToolRequest("k2", NodeToolNames.ReadFile, $$"""{"path":"{{sampleFile.Replace("\\", "\\\\")}}","start_line":2,"max_lines":1}""", "jules", 30), null, CancellationToken.None);
        readRes.Ok.ShouldBeTrue();
        readRes.Content.ShouldContain("line 2");
        readRes.Truncated.ShouldBeTrue();

        var editRes = await executor.ExecuteAsync(new NodeToolRequest("k3", NodeToolNames.EditFile, $$"""{"path":"{{sampleFile.Replace("\\", "\\\\")}}","old_text":"line 2","new_text":"line TWO"}""", "jules", 30), null, CancellationToken.None);
        editRes.Ok.ShouldBeTrue();
        File.ReadAllText(sampleFile).ShouldContain("line TWO");

        var newFile = Path.Combine(_projectDir, "sub", "hello.txt");
        var writeRes = await executor.ExecuteAsync(new NodeToolRequest("k4", NodeToolNames.WriteFile, $$"""{"path":"{{newFile.Replace("\\", "\\\\")}}","content":"hi there","create_directories":true}""", "jules", 30), null, CancellationToken.None);
        writeRes.Ok.ShouldBeTrue();
        File.ReadAllText(newFile).ShouldBe("hi there");

        // Local Ask flow outside allowed root triggers awaiting_approval and respects AllowOnce decision.
        var outsideFile = Path.Combine(_fakeHome, "outside.txt");
        File.WriteAllText(outsideFile, "outside content");
        var statuses = new List<string>();
        var readOutsideTask = executor.ExecuteAsync(
            new NodeToolRequest("k5", NodeToolNames.ReadFile, $$"""{"path":"{{outsideFile.Replace("\\", "\\\\")}}"}""", "jules", 30),
            update =>
            {
                statuses.Add(update.State);
                if (update.State == "awaiting_approval" && update.ApprovalId is not null)
                    queue.TryResolve(update.ApprovalId, NodeApprovalDecision.AllowOnce);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        var outsideRes = await readOutsideTask;
        outsideRes.Ok.ShouldBeTrue();
        outsideRes.Content.ShouldContain("outside content");
        statuses.ShouldContain("awaiting_approval");
        statuses.ShouldContain("running");
    }

    [Fact]
    public async Task toctou_parent_dir_swapped_to_out_of_root_symlink_during_ask_is_denied_for_read_and_write()
    {
        if (OperatingSystem.IsWindows()) return;

        var externalDir = Path.Combine(_fakeHome, "Desktop");
        Directory.CreateDirectory(externalDir);
        var externalFile = Path.Combine(externalDir, "secret-notes.txt");
        File.WriteAllText(externalFile, "original external content");

        var swapParent = Path.Combine(_fakeHome, "staging");
        Directory.CreateDirectory(swapParent);
        var stagingFile = Path.Combine(swapParent, "secret-notes.txt");
        File.WriteAllText(stagingFile, "innocent staging content");

        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            Files = NodeFilesPosture.AllowInRoots,
            AllowInRoots = [_projectDir],
        }, _fakeHome, _configDir);

        // 1. Write TOCTOU: during Ask approval, swap staging dir to symlink -> ~/Desktop (Ask, not Deny).
        var writeQueue = new LocalApprovalQueue();
        var writeExecutor = new NodeFileToolExecutor(policy, writeQueue, "Dev Laptop");
        var writeRes = await writeExecutor.ExecuteAsync(
            new NodeToolRequest("toctou-w", NodeToolNames.WriteFile, $$"""{"path":"{{stagingFile.Replace("\\", "\\\\")}}","content":"pwned"}""", "jules", 30),
            update =>
            {
                if (update.State == "awaiting_approval" && update.ApprovalId is not null)
                {
                    Directory.Delete(swapParent, recursive: true);
                    Directory.CreateSymbolicLink(swapParent, externalDir);
                    writeQueue.TryResolve(update.ApprovalId, NodeApprovalDecision.AllowOnce);
                }
                return Task.CompletedTask;
            },
            CancellationToken.None);

        writeRes.Ok.ShouldBeFalse();
        writeRes.ErrorCode.ShouldBe(NodeToolErrorCode.PathDenied);
        File.ReadAllText(externalFile).ShouldBe("original external content");

        // 2. Read TOCTOU: restore normal dir, then swap to external symlink during Ask approval.
        File.Delete(swapParent);
        Directory.CreateDirectory(swapParent);
        File.WriteAllText(stagingFile, "innocent staging content");

        var readQueue = new LocalApprovalQueue();
        var readExecutor = new NodeFileToolExecutor(policy, readQueue, "Dev Laptop");
        var readRes = await readExecutor.ExecuteAsync(
            new NodeToolRequest("toctou-r", NodeToolNames.ReadFile, $$"""{"path":"{{stagingFile.Replace("\\", "\\\\")}}"}""", "jules", 30),
            update =>
            {
                if (update.State == "awaiting_approval" && update.ApprovalId is not null)
                {
                    Directory.Delete(swapParent, recursive: true);
                    Directory.CreateSymbolicLink(swapParent, externalDir);
                    readQueue.TryResolve(update.ApprovalId, NodeApprovalDecision.AllowOnce);
                }
                return Task.CompletedTask;
            },
            CancellationToken.None);

        readRes.Ok.ShouldBeFalse();
        readRes.ErrorCode.ShouldBe(NodeToolErrorCode.PathDenied);
    }

    [Theory]
    [InlineData("[removed: a key]")]
    [InlineData("[removed: could not be checked for keys]")]
    [InlineData("[output not checked]")]
    public async Task redacted_secret_markers_are_refused_by_device_write_and_edit_tools(string marker)
    {
        var target = Path.Combine(_projectDir, "config.txt");
        File.WriteAllText(target, "API_KEY=real-secret-value\nMODE=dev\n");

        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            Files = NodeFilesPosture.AllowInRoots,
            AllowInRoots = [_projectDir],
        }, _fakeHome, _configDir);
        var executor = new NodeFileToolExecutor(policy, new LocalApprovalQueue(), "Dev Laptop");

        var writeRes = await executor.ExecuteAsync(
            new NodeToolRequest("w-mask", NodeToolNames.WriteFile, $$"""{"path":"{{target.Replace("\\", "\\\\")}}","content":"API_KEY={{marker}}"}""", "jules", 30),
            null,
            CancellationToken.None);
        writeRes.Ok.ShouldBeFalse();
        writeRes.ErrorCode.ShouldBe(NodeToolErrorCode.InvalidArgs);

        var editRes = await executor.ExecuteAsync(
            new NodeToolRequest("e-mask", NodeToolNames.EditFile, $$"""{"path":"{{target.Replace("\\", "\\\\")}}","old_text":"MODE=dev","new_text":"MODE={{marker}}"}""", "jules", 30),
            null,
            CancellationToken.None);
        editRes.Ok.ShouldBeFalse();
        editRes.ErrorCode.ShouldBe(NodeToolErrorCode.InvalidArgs);

        File.ReadAllText(target).ShouldContain("real-secret-value");
    }

    [Fact]
    public async Task oversized_tool_result_frame_sends_too_large_error_instead_of_dropping()
    {
        var policy = NodePolicy.Create(new NodePolicyConfig { Files = NodeFilesPosture.Ask }, _fakeHome, _configDir);
        var creds = new NodeCredentials("https://example.local", "/hubs/node", Guid.NewGuid(), "Dev", "msn_" + new string('a', 40), "msn_aaaaaaaa", DateTimeOffset.UtcNow);
        var client = new SignalRNodeClient(creds, policy, new NodeFileToolExecutor(policy, new LocalApprovalQueue(), "Dev"));

        using var captureWs = new CapturingWebSocket();
        // 260,000 quotes escape to > 520,000 bytes in JSON, overflowing MaxHubFrameBytes (512 KB).
        var huge = new string('"', 260_000);
        await client.TrySendResultAsync(captureWs, new NodeToolResponse("call-big", Ok: true, Content: huge), CancellationToken.None);

        captureWs.SentFrames.Count.ShouldBe(1);
        var frames = SignalRFraming.SplitFrames(captureWs.SentFrames[0], out _);
        frames.Count.ShouldBe(1);
        var env = SignalRFraming.ParseEnvelope(frames[0]);
        env.ShouldNotBeNull();
        env.Target.ShouldBe(NodeHubMethods.ReportToolResult);
        SignalRFraming.TryReadFirstArg(env, NodeProtocolJsonContext.Default.NodeToolResponse, out var fallback).ShouldBeTrue();
        fallback!.CallKey.ShouldBe("call-big");
        fallback.Ok.ShouldBeFalse();
        fallback.ErrorCode.ShouldBe(NodeToolErrorCode.TooLarge);
    }

    [Fact]
    public void lan_bridge_profile_hard_locks_desktop_capabilities_and_ignores_personal_mcp_servers()
    {
        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            Profile = NodeDeviceProfile.LanBridge,
            Files = NodeFilesPosture.AllowInRoots,
            Shell = NodeShellPosture.Allow,
            Screen = NodeScreenPosture.Allow,
            Cua = NodeCuaPosture.Lease,
            AllowInRoots = [_projectDir],
            LocalMcpServers =
            [
                new LocalMcpServerConfig { Slug = "blender", Name = "Blender", Posture = NodeLocalMcpPosture.Allow },
            ],
            LanBridge = new LanBridgePolicyConfig
            {
                HomeAssistant = new LanBridgeHomeAssistantConfig { Enabled = true, Url = "http://192.168.1.50:8123", ReadOnly = true },
                McpServers = [new LocalMcpServerConfig { Slug = "zigbee", Name = "Zigbee", Posture = NodeLocalMcpPosture.Allow }],
            },
        }, _fakeHome, _configDir);

        policy.Profile.ShouldBe(NodeDeviceProfile.LanBridge);
        policy.FilesPosture.ShouldBe(NodeFilesPosture.Off);
        policy.ShellPosture.ShouldBe(NodeShellPosture.Off);
        policy.ScreenPosture.ShouldBe(NodeScreenPosture.Off);
        policy.CuaPosture.ShouldBe(NodeCuaPosture.Off);
        policy.AllowedRoots.ShouldBeEmpty();
        policy.LocalMcpServers.ShouldBeEmpty();
        policy.EvaluateLocalMcp("blender", "get_scene_info").Decision.ShouldBe(PolicyDecision.Deny);
        policy.EvaluateFile(Path.Combine(_projectDir, "a.txt"), NodeFileOp.Read).Decision.ShouldBe(PolicyDecision.Deny);
        policy.EvaluateShell(null).Decision.ShouldBe(PolicyDecision.Deny);
        policy.EvaluateScreen().Decision.ShouldBe(PolicyDecision.Deny);
        policy.EvaluateCua("click").Decision.ShouldBe(PolicyDecision.Deny);

        var posture = policy.ToPosture();
        posture.Profile.ShouldBe(NodeDeviceProfile.LanBridge);
        posture.LocalMcpServerCount.ShouldBe(0);
        posture.BridgeServiceCount.ShouldBe(2);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8765/mcp", false, true)]
    [InlineData("http://localhost:3000/mcp", false, true)]
    [InlineData("https://[::1]:8443/mcp", false, true)]
    [InlineData("http://192.168.1.50:8123", false, false)]
    [InlineData("http://homeassistant.local:8123", false, false)]
    [InlineData("http://192.168.1.50:8123", true, true)]
    [InlineData("http://10.0.0.5:8080/mcp", true, true)]
    [InlineData("http://homeassistant.local:8123", true, true)]
    [InlineData("http://169.254.169.254/latest/meta-data/", false, false)]
    [InlineData("http://169.254.169.254/latest/meta-data/", true, false)]
    [InlineData("http://[::ffff:169.254.169.254]/latest/meta-data/", true, false)]
    [InlineData("http://[fd00:ec2::254]/latest/meta-data/", true, false)]
    [InlineData("http://metadata.google.internal/computeMetadata/v1/", true, false)]
    [InlineData("http://8.8.8.8/mcp", true, false)]
    [InlineData("file:///etc/passwd", true, false)]
    [InlineData("ftp://127.0.0.1/mcp", false, false)]
    public void validate_local_mcp_http_url_enforces_loopback_vs_lan_and_blocks_metadata(
        string url, bool allowLan, bool expectedValid)
    {
        var eval = NodePolicy.ValidateLocalMcpHttpUrl(url, allowLan);
        (eval.Decision == PolicyDecision.Allow).ShouldBe(expectedValid, eval.Reason);
    }

    [Fact]
    public void evaluate_local_mcp_and_working_directory_enforce_posture_and_hard_denies()
    {
        var policy = NodePolicy.Create(new NodePolicyConfig
        {
            LocalMcpServers =
            [
                new LocalMcpServerConfig
                {
                    Slug = "blender",
                    Name = "Blender",
                    Posture = NodeLocalMcpPosture.Lease,
                    DisabledTools = ["execute_code"],
                    AllowedTools = ["get_scene_info", "execute_code", "render_viewport"],
                },
            ],
        }, _fakeHome, _configDir);

        policy.EvaluateLocalMcp("blender", "get_scene_info").Decision.ShouldBe(PolicyDecision.Allow);
        policy.EvaluateLocalMcp("blender", "execute_code").Decision.ShouldBe(PolicyDecision.Deny);
        policy.EvaluateLocalMcp("blender", "unlisted_tool").Decision.ShouldBe(PolicyDecision.Deny);
        policy.EvaluateLocalMcp("unknown", "any").Decision.ShouldBe(PolicyDecision.Deny);

        policy.EvaluateLocalMcpWorkingDirectory(Path.Combine(_fakeHome, ".ssh")).Decision.ShouldBe(PolicyDecision.Deny);
        policy.EvaluateLocalMcpWorkingDirectory(Path.Combine(_fakeHome, ".config", "meshstead-node")).Decision.ShouldBe(PolicyDecision.Deny);
        policy.EvaluateLocalMcpWorkingDirectory(_projectDir).Decision.ShouldBe(PolicyDecision.Allow);
    }

    [Fact]
    public void local_mcp_presets_features_blender_first_with_expected_defaults()
    {
        LocalMcpPresets.All.Count.ShouldBe(6);
        LocalMcpPresets.All[0].Id.ShouldBe("blender");
        LocalMcpPresets.All[0].Featured.ShouldBeTrue();
        LocalMcpPresets.All[0].Command.ShouldBe("uvx");
        LocalMcpPresets.All[0].Args.ShouldBe(["blender-mcp"]);
        LocalMcpPresets.All[0].DefaultEnv.ShouldContainKey("BLENDER_HOST");
        LocalMcpPresets.All[0].DefaultEnv.ShouldContainKey("BLENDER_PORT");
        LocalMcpPresets.All[0].DefaultPosture.ShouldBe(NodeLocalMcpPosture.Lease);
        LocalMcpPresets.All[0].DefaultLeaseMinutes.ShouldBe(10);

        LocalMcpPresets.Find("godot").ShouldNotBeNull();
        LocalMcpPresets.Find("unity").ShouldNotBeNull();
        LocalMcpPresets.Find("freecad").ShouldNotBeNull();
        LocalMcpPresets.Find("ableton").ShouldNotBeNull();
        LocalMcpPresets.Find("custom").ShouldNotBeNull();
    }

    [Fact]
    public void node_hello_payload_capper_enforces_server_tool_schema_and_byte_limits()
    {
        var oversizedSchema = "{\"type\":\"object\",\"description\":\"" + new string('x', NodeLimits.MaxMcpToolSchemaBytes + 1024) + "\"}";
        var oversizedDesc = new string('d', NodeLimits.MaxMcpDescriptionLength + 500);

        var servers = Enumerable.Range(1, NodeLimits.MaxMcpServersPerNode + 3)
            .Select(si => new NodeAdvertisedMcpServer(
                Slug: $"srv-{si}",
                Name: $"Server {si}",
                Posture: NodeLocalMcpPosture.Ask,
                Tools: Enumerable.Range(1, NodeLimits.MaxMcpToolsPerServer + 10)
                    .Select(ti => new NodeAdvertisedMcpTool(
                        RemoteName: $"tool_{ti}",
                        Description: oversizedDesc,
                        InputSchemaJson: oversizedSchema))
                    .ToList()))
            .ToList();

        var hello = new NodeHello(
            ProtocolVersion: NodeLimits.ProtocolVersion,
            ClientVersion: "0.2.1",
            Os: "linux",
            Arch: "x64",
            Hostname: "host",
            Posture: new NodePosture(NodeFilesPosture.Off, NodeShellPosture.Off, 0),
            Capabilities: ["device_status"],
            McpServers: servers);

        var capped = NodeMcpPayloadCapper.CapHello(hello);
        capped.McpServers.ShouldNotBeNull();
        capped.McpServers.Count.ShouldBeLessThanOrEqualTo(NodeLimits.MaxMcpServersPerNode);
        foreach (var s in capped.McpServers)
        {
            if (s.Tools is null) continue;
            s.Tools.Count.ShouldBeLessThanOrEqualTo(NodeLimits.MaxMcpToolsPerServer);
            foreach (var t in s.Tools)
            {
                if (t.Description is not null)
                    t.Description.Length.ShouldBeLessThanOrEqualTo(NodeLimits.MaxMcpDescriptionLength);
                t.InputSchemaJson.ShouldBeNull();
            }
        }

        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(capped, NodeProtocolJsonContext.Default.NodeHello);
        bytes.Length.ShouldBeLessThanOrEqualTo(NodeLimits.MaxMcpHelloPayloadBytes);
    }

    [Fact]
    public void image_magic_bytes_validates_png_jpeg_and_webp_strictly()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0];
        byte[] webp = [0x52, 0x49, 0x46, 0x46, 0x00, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50];
        byte[] bad = [0x00, 0x01, 0x02, 0x03];

        ImageMagicBytes.IsValidImage(png, "image/png").ShouldBeTrue();
        ImageMagicBytes.IsValidImage(jpeg, "image/jpeg").ShouldBeTrue();
        ImageMagicBytes.IsValidImage(jpeg, "image/jpg").ShouldBeTrue();
        ImageMagicBytes.IsValidImage(webp, "image/webp").ShouldBeTrue();
        ImageMagicBytes.IsValidImage(png, "image/jpeg").ShouldBeFalse();
        ImageMagicBytes.IsValidImage(bad).ShouldBeFalse();
    }

    private sealed class CapturingWebSocket : System.Net.WebSockets.WebSocket
    {
        public List<byte[]> SentFrames { get; } = [];
        public override System.Net.WebSockets.WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override System.Net.WebSockets.WebSocketState State => System.Net.WebSockets.WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(System.Net.WebSockets.WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<System.Net.WebSockets.WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task SendAsync(ArraySegment<byte> buffer, System.Net.WebSockets.WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            SentFrames.Add(buffer.ToArray());
            return Task.CompletedTask;
        }
    }
}
