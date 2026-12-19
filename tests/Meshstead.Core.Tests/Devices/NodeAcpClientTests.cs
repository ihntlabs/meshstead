using System.Collections.Concurrent;
using System.Text.Json;
using Meshstead.Node;
using Meshstead.NodeProtocol;

namespace Meshstead.Core.Tests.Devices;

public sealed class NodeAcpClientTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _homeDir;
    private readonly string _configDir;
    private readonly string _workspaceDir;
    private readonly string _mockScriptPath;

    public NodeAcpClientTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"meshstead-acp-tests-{Guid.NewGuid():N}");
        _homeDir = Path.Combine(_tempRoot, "home");
        _configDir = Path.Combine(_homeDir, ".config", "meshstead-node");
        _workspaceDir = Path.Combine(_tempRoot, "repo");
        Directory.CreateDirectory(_homeDir);
        if (!OperatingSystem.IsWindows())
            Directory.CreateDirectory(_configDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else
            Directory.CreateDirectory(_configDir);
        Directory.CreateDirectory(_workspaceDir);
        _mockScriptPath = Path.Combine(_tempRoot, "mock_acp.py");
        File.WriteAllText(_mockScriptPath, MockAcpPythonScript);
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

    private NodePolicy CreatePolicy(
        LocalAcpAgentConfig? agent = null,
        NodeWorkspacePosture posture = NodeWorkspacePosture.DevToolchain,
        List<NodeWorkspaceRootConfig>? roots = null,
        NodeDeviceProfile profile = NodeDeviceProfile.Personal)
    {
        var cfg = new NodePolicyConfig
        {
            Profile = profile,
            WorkspacePosture = posture,
            WorkspaceRoots = roots ?? [new NodeWorkspaceRootConfig("myrepo", _workspaceDir)],
            AcpAgents = agent is null
                ? [new LocalAcpAgentConfig("mock", NodeAcpPresetKind.Custom, "Mock Agent", "myrepo", "python3", [_mockScriptPath])]
                : [agent],
            ApprovalTimeoutSeconds = 30,
        };
        return NodePolicy.Create(cfg, _homeDir, _configDir);
    }

    [Fact]
    public void protocol_json_context_round_trips_all_acp_dtos_and_signalr_framing()
    {
        var hello = new NodeHello(
            NodeLimits.ProtocolVersion,
            "1.0.0",
            "Linux",
            "X64",
            "devbox",
            new NodePosture(NodeFilesPosture.Ask, NodeShellPosture.Off, 1),
            NodeToolNames.Phase4All,
            Agents: [new NodeAdvertisedAgent("claude-code", NodeAcpPresetKind.ClaudeCode, "Claude Code", "myrepo")]);

        var helloJson = JsonSerializer.Serialize(hello, NodeProtocolJsonContext.Default.NodeHello);
        var helloBack = JsonSerializer.Deserialize(helloJson, NodeProtocolJsonContext.Default.NodeHello);
        helloBack.ShouldNotBeNull();
        helloBack.Agents.ShouldNotBeNull();
        helloBack.Agents.Count.ShouldBe(1);
        helloBack.Agents[0].Slug.ShouldBe("claude-code");
        helloBack.Agents[0].DefaultRootAlias.ShouldBe("myrepo");

        var startArgs = new AcpTurnStartArgs(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "claude-code",
            "sess-1",
            "Hello",
            "Prior summary",
            "myrepo",
            WsTargetMode.Worktree,
            "feat/acp",
            "p-1-acp",
            AutoApproveAll: true);
        var startBack = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(startArgs, NodeProtocolJsonContext.Default.AcpTurnStartArgs),
            NodeProtocolJsonContext.Default.AcpTurnStartArgs);
        startBack.ShouldBe(startArgs);

        var reply = new AcpTurnReply("sess-2", "Done!", "end_turn", ReCreatedSession: true);
        var replyBack = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(reply, NodeProtocolJsonContext.Default.AcpTurnReply),
            NodeProtocolJsonContext.Default.AcpTurnReply);
        replyBack.ShouldBe(reply);

        var streamEvent = new NodeAcpStreamEvent(
            "call-1",
            3,
            NodeAcpEventKinds.PermissionRequest,
            Permission: new NodeAcpPermissionPrompt(
                "perm-abc",
                "Run git status",
                "execute",
                [
                    new NodeAcpPermissionOption("allow-1", "Allow once", "allow_once"),
                    new NodeAcpPermissionOption("allow-all", "Allow always", "allow_always"),
                    new NodeAcpPermissionOption("deny-1", "Deny", "reject_once"),
                ]),
            Plan: [new NodeAcpPlanItem("Inspect code", "in_progress")]);

        var framed = SignalRFraming.EncodeAcpEvent(streamEvent);
        var split = SignalRFraming.SplitFrames(framed, out var rem);
        rem.Length.ShouldBe(0);
        split.Count.ShouldBe(1);
        var env = SignalRFraming.ParseEnvelope(split[0]);
        env.ShouldNotBeNull();
        env.Target.ShouldBe(NodeHubMethods.ReportAcpEvent);
        SignalRFraming.TryReadFirstArg(env, NodeProtocolJsonContext.Default.NodeAcpStreamEvent, out var evBack).ShouldBeTrue();
        evBack!.Permission!.Options.Count.ShouldBe(3);
        evBack.Plan![0].Status.ShouldBe("in_progress");

        var decision = new NodeAcpPermissionDecision("call-1", "perm-abc", Granted: true, Mode: "turn");
        var decFramed = SignalRFraming.EncodeAcpPermissionDecision(decision);
        var decSplit = SignalRFraming.SplitFrames(decFramed, out _);
        var decEnv = SignalRFraming.ParseEnvelope(decSplit[0]);
        decEnv.ShouldNotBeNull();
        decEnv.Target.ShouldBe(NodeHubMethods.DeliverAcpPermissionDecision);
        SignalRFraming.TryReadAcpPermissionDecision(decEnv, out var decBack).ShouldBeTrue();
        decBack.ShouldBe(decision);
    }

    [Fact]
    public void policy_normalizes_presets_caps_agents_hides_custom_command_and_blocks_lan_bridge()
    {
        NodeAcpPresets.Find("claude-code")!.Command.ShouldBe("claude-agent-acp");
        NodeAcpPresets.Find("hermes")!.Args.ShouldBe(["acp"]);
        NodeAcpPresets.Find("codex")!.Command.ShouldBe("codex-acp");
        NodeAcpPresets.Find("gemini-cli")!.Args.ShouldBe(["--acp"]);
        NodeAcpPresets.Find("opencode")!.Args.ShouldBe(["acp"]);
        NodeAcpPresets.Find("copilot")!.Args.ShouldBe(["--acp", "--stdio"]);
        NodeAcpPresets.Find("custom")!.Command.ShouldBeNull();

        NodeAcpSlug.TryNormalize("Claude-1", out var norm).ShouldBeTrue();
        norm.ShouldBe("claude-1");
        NodeAcpSlug.TryNormalize("-bad", out _).ShouldBeFalse();
        NodeAcpSlug.TryNormalize("bad_slug", out _).ShouldBeFalse();
        NodeAcpSlug.TryNormalize(new string('a', 22), out _).ShouldBeFalse();

        var agents = new List<LocalAcpAgentConfig>();
        for (var i = 0; i < 10; i++)
            agents.Add(new LocalAcpAgentConfig($"agent-{i}", NodeAcpPresetKind.Custom, $"Agent {i}", "myrepo", "/usr/bin/secret-bin", ["--flag"]));
        var cfg = new NodePolicyConfig { AcpAgents = agents };
        var policy = NodePolicy.Create(cfg, _homeDir, _configDir);
        policy.AcpAgents.Count.ShouldBe(NodeLimits.MaxAcpAgents);

        var advertised = policy.GetAdvertisedAgents();
        advertised.Count.ShouldBe(NodeLimits.MaxAcpAgents);
        var advJson = JsonSerializer.Serialize(advertised, NodeProtocolJsonContext.Default.IReadOnlyListNodeAdvertisedAgent);
        advJson.ShouldNotContain("secret-bin");
        advJson.ShouldNotContain("--flag");

        var lanPolicy = NodePolicy.Create(cfg.withLanBridge(), _homeDir, _configDir);
        lanPolicy.AcpAgents.Count.ShouldBe(0);
        lanPolicy.GetAdvertisedAgents().Count.ShouldBe(0);
    }

    [Fact]
    public void start_unconditionally_blocks_node_config_dir_and_hard_blocks_meshstead_node_env()
    {
        var unconfinedPolicy = CreatePolicy(posture: NodeWorkspacePosture.Unconfined);

        Should.Throw<UnauthorizedAccessException>(() =>
            NodeAcpClient.Start("python3", [_mockScriptPath], _configDir, unconfinedPolicy));

        var subDir = Path.Combine(_configDir, "nested");
        Directory.CreateDirectory(subDir);
        Should.Throw<UnauthorizedAccessException>(() =>
            NodeAcpClient.Start("python3", [_mockScriptPath], subDir, unconfinedPolicy));
    }

    [Fact]
    public async Task runner_streams_events_scrubs_secrets_blocks_node_env_and_falls_back_on_session_load_error()
    {
        const string fakeOwnToken = "msn_test_own_token_abcdefghijklmnopqrstuvwxyz1234";
        const string fakeGhToken = "ghp_123456789012345678901234567890123456";
        var prevNodeEnv = Environment.GetEnvironmentVariable("MESHSTEAD_NODE_SECRET_TEST");
        Environment.SetEnvironmentVariable("MESHSTEAD_NODE_SECRET_TEST", "SUPER_SENSITIVE_VALUE");
        try
        {
            var policy = CreatePolicy(posture: NodeWorkspacePosture.Unconfined);
            var runner = new NodeAcpRunner(policy, ownToken: fakeOwnToken);
            var events = new ConcurrentQueue<NodeAcpStreamEvent>();

            var args = new AcpTurnStartArgs(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "mock",
                ExistingSessionId: "expired-session",
                PromptText: $"HELLO_STREAM own={fakeOwnToken} gh={fakeGhToken}",
                FallbackHistorySummary: "[PRIOR_CONTEXT_SUMMARY]");

            var req = new NodeToolRequest(
                "call-stream-1",
                NodeToolNames.AcpTurn,
                JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.AcpTurnStartArgs),
                "Mock Agent",
                TimeoutSeconds: 30);

            var resp = await runner.ExecuteTurnAsync(req, ev =>
            {
                events.Enqueue(ev);
                return Task.CompletedTask;
            }, CancellationToken.None);

            resp.Ok.ShouldBeTrue(resp.ErrorMessage);
            var reply = JsonSerializer.Deserialize(resp.Content, NodeProtocolJsonContext.Default.AcpTurnReply);
            reply.ShouldNotBeNull();
            reply.ReCreatedSession.ShouldBeTrue();
            reply.SessionId.ShouldBe("new-session-42");
            reply.StopReason.ShouldBe("end_turn");

            // Fallback summary must have been prepended, and MESHSTEAD_NODE_* must have been stripped even under Unconfined!
            reply.FinalText.ShouldContain("PRIOR_CONTEXT_SUMMARY");
            reply.FinalText.ShouldContain("NODE_ENV_PRESENT=False");
            reply.FinalText.ShouldNotContain("SUPER_SENSITIVE_VALUE");
            reply.FinalText.ShouldNotContain(fakeOwnToken);
            reply.FinalText.ShouldNotContain(fakeGhToken);
            reply.FinalText.ShouldContain(NodeSecretScrubber.Removed);

            var list = events.ToList();
            list.ShouldContain(e => e.Kind == NodeAcpEventKinds.ThoughtDelta && e.Text!.Contains("Thinking"));
            list.ShouldContain(e => e.Kind == NodeAcpEventKinds.Plan && e.Plan!.Count == 2);
            list.ShouldContain(e => e.Kind == NodeAcpEventKinds.ToolStarted && e.ToolCallId == "tc-1");
            list.ShouldContain(e => e.Kind == NodeAcpEventKinds.ToolUpdated && e.ToolStatus == "completed");
            list.ShouldContain(e => e.Kind == NodeAcpEventKinds.TextDelta);

            // Verify every single emitted frame was scrubbed!
            var allSerialized = string.Join("\n", list.Select(e => JsonSerializer.Serialize(e, NodeProtocolJsonContext.Default.NodeAcpStreamEvent)));
            allSerialized.ShouldNotContain(fakeOwnToken);
            allSerialized.ShouldNotContain(fakeGhToken);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MESHSTEAD_NODE_SECRET_TEST", prevNodeEnv);
        }
    }

    [Fact]
    public async Task runner_resumes_existing_session_without_prepending_fallback_summary()
    {
        var policy = CreatePolicy();
        var runner = new NodeAcpRunner(policy);

        var args = new AcpTurnStartArgs(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "mock",
            ExistingSessionId: "valid-session-99",
            PromptText: "RESUME_TEST",
            FallbackHistorySummary: "[SHOULD_NOT_APPEAR]");

        var req = new NodeToolRequest(
            "call-resume-1",
            NodeToolNames.AcpTurn,
            JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.AcpTurnStartArgs),
            "Mock Agent",
            TimeoutSeconds: 30);

        var resp = await runner.ExecuteTurnAsync(req, _ => Task.CompletedTask, CancellationToken.None);
        resp.Ok.ShouldBeTrue(resp.ErrorMessage);
        var reply = JsonSerializer.Deserialize(resp.Content, NodeProtocolJsonContext.Default.AcpTurnReply)!;
        reply.ReCreatedSession.ShouldBeFalse();
        reply.SessionId.ShouldBe("valid-session-99");
        reply.FinalText.ShouldNotContain("SHOULD_NOT_APPEAR");
    }

    [Fact]
    public async Task permission_race_server_wins_dismisses_local_and_turn_mode_auto_approves_next_prompt()
    {
        var policy = CreatePolicy();
        var localQueue = new LocalApprovalQueue();
        var promptReceived = new TaskCompletionSource<NodeAcpPermissionPrompt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var localEvents = new ConcurrentQueue<NodeAcpStreamEvent>();
        var runner = new NodeAcpRunner(policy, approvals: localQueue);

        var args = new AcpTurnStartArgs(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "mock",
            ExistingSessionId: null,
            PromptText: "PERM_DOUBLE_TEST",
            FallbackHistorySummary: null);

        var req = new NodeToolRequest(
            "call-perm-srv",
            NodeToolNames.AcpTurn,
            JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.AcpTurnStartArgs),
            "Mock Agent",
            TimeoutSeconds: 30);

        var turnTask = runner.ExecuteTurnAsync(req, ev =>
        {
            localEvents.Enqueue(ev);
            if (ev.Kind == NodeAcpEventKinds.PermissionRequest && ev.Permission is not null)
                promptReceived.TrySetResult(ev.Permission);
            return Task.CompletedTask;
        }, CancellationToken.None);

        var perm = await promptReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Wait briefly so the local queue entry is registered.
        await WaitUntilAsync(() => localQueue.PendingCount == 1, TimeSpan.FromSeconds(3));

        // Server wins with mode="turn" (allow_always). Second prompt inside the mock should auto-approve without a 2nd prompt!
        runner.DeliverServerPermissionDecision(new NodeAcpPermissionDecision("call-perm-srv", perm.PermissionId, Granted: true, Mode: "turn"))
            .ShouldBeTrue();

        var resp = await turnTask.WaitAsync(TimeSpan.FromSeconds(5));
        resp.Ok.ShouldBeTrue(resp.ErrorMessage);
        var reply = JsonSerializer.Deserialize(resp.Content, NodeProtocolJsonContext.Default.AcpTurnReply)!;
        reply.FinalText.ShouldContain("PERM1=opt-always");
        reply.FinalText.ShouldContain("PERM2=opt-always");

        // Local queue must have been dismissed and no permission_resolved_locally emitted.
        await WaitUntilAsync(() => localQueue.PendingCount == 0, TimeSpan.FromSeconds(3));
        localEvents.Count(e => e.Kind == NodeAcpEventKinds.PermissionRequest).ShouldBe(1);
        localEvents.ShouldNotContain(e => e.Kind == NodeAcpEventKinds.PermissionResolvedLocally);
    }

    [Fact]
    public async Task permission_race_local_wins_emits_resolved_locally_and_answers_acp()
    {
        var policy = CreatePolicy();
        var localQueue = new LocalApprovalQueue();
        var localPromptTcs = new TaskCompletionSource<NodeApprovalPrompt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolvedLocallyTcs = new TaskCompletionSource<NodeAcpStreamEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new NodeAcpRunner(
            policy,
            approvals: localQueue,
            onLocalPrompt: p => localPromptTcs.TrySetResult(p));

        var args = new AcpTurnStartArgs(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "mock",
            ExistingSessionId: null,
            PromptText: "PERM_SINGLE_TEST",
            FallbackHistorySummary: null);

        var req = new NodeToolRequest(
            "call-perm-local",
            NodeToolNames.AcpTurn,
            JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.AcpTurnStartArgs),
            "Mock Agent",
            TimeoutSeconds: 30);

        var turnTask = runner.ExecuteTurnAsync(req, ev =>
        {
            if (ev.Kind == NodeAcpEventKinds.PermissionResolvedLocally)
                resolvedLocallyTcs.TrySetResult(ev);
            return Task.CompletedTask;
        }, CancellationToken.None);

        var localPrompt = await localPromptTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        localQueue.TryResolve(localPrompt.ApprovalId, NodeApprovalDecision.AllowOnce).ShouldBeTrue();

        var resolvedEv = await resolvedLocallyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        resolvedEv.LocallyGranted.ShouldBe(true);
        resolvedEv.LocalMode.ShouldBe("once");

        var resp = await turnTask.WaitAsync(TimeSpan.FromSeconds(5));
        resp.Ok.ShouldBeTrue(resp.ErrorMessage);
        var reply = JsonSerializer.Deserialize(resp.Content, NodeProtocolJsonContext.Default.AcpTurnReply)!;
        reply.FinalText.ShouldContain("PERM1=opt-once");
    }

    [Fact]
    public async Task cancel_sends_session_cancel_and_tears_down_process_group()
    {
        var policy = CreatePolicy();
        var runner = new NodeAcpRunner(policy);
        var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelMarker = Path.Combine(_workspaceDir, "got_cancel.txt");

        var args = new AcpTurnStartArgs(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "mock",
            ExistingSessionId: null,
            PromptText: $"HANG_UNTIL_CANCEL:{cancelMarker}",
            FallbackHistorySummary: null);

        var req = new NodeToolRequest(
            "call-cancel-1",
            NodeToolNames.AcpTurn,
            JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.AcpTurnStartArgs),
            "Mock Agent",
            TimeoutSeconds: 30);

        using var cts = new CancellationTokenSource();
        var turnTask = runner.ExecuteTurnAsync(req, ev =>
        {
            if (ev.Kind == NodeAcpEventKinds.TextDelta)
                startedTcs.TrySetResult();
            return Task.CompletedTask;
        }, cts.Token);

        await startedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        var resp = await turnTask.WaitAsync(TimeSpan.FromSeconds(6));
        resp.Ok.ShouldBeFalse();
        resp.ErrorCode.ShouldBe(NodeToolErrorCode.Cancelled);
        File.Exists(cancelMarker).ShouldBeTrue("Expected ACP agent to receive session/cancel before kill.");
    }

    [Fact]
    public async Task runner_enforces_max_concurrent_acp_turns()
    {
        var policy = CreatePolicy();
        var runner = new NodeAcpRunner(policy);
        var ready1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();

        NodeToolRequest MakeReq(string key) => new(
            key,
            NodeToolNames.AcpTurn,
            JsonSerializer.Serialize(new AcpTurnStartArgs(Guid.NewGuid(), Guid.NewGuid(), "mock", null, "HANG_FOREVER", null), NodeProtocolJsonContext.Default.AcpTurnStartArgs),
            "Mock",
            30);

        var t1 = runner.ExecuteTurnAsync(MakeReq("c1"), ev => { if (ev.Kind == NodeAcpEventKinds.TextDelta) ready1.TrySetResult(); return Task.CompletedTask; }, cts.Token);
        var t2 = runner.ExecuteTurnAsync(MakeReq("c2"), ev => { if (ev.Kind == NodeAcpEventKinds.TextDelta) ready2.TrySetResult(); return Task.CompletedTask; }, cts.Token);

        await Task.WhenAll(ready1.Task, ready2.Task).WaitAsync(TimeSpan.FromSeconds(5));

        var t3 = await runner.ExecuteTurnAsync(MakeReq("c3"), _ => Task.CompletedTask, CancellationToken.None);
        t3.Ok.ShouldBeFalse();
        t3.ErrorMessage!.ShouldContain("2 concurrent");

        cts.Cancel();
        await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(6));
    }

    [Fact]
    public async Task doctor_verifies_handshake_missing_binary_and_timeout()
    {
        var policy = CreatePolicy();
        var okReport = await NodeAcpDoctor.RunAsync(policy.AcpAgents[0], policy);
        okReport.Healthy.ShouldBeTrue(okReport.Message);
        okReport.SupportsLoadSession.ShouldBeTrue();
        okReport.AgentName.ShouldBe("mock-acp");

        var missing = new LocalAcpAgentConfig("missing", NodeAcpPresetKind.Custom, "Missing", null, "definitely-not-a-real-binary-xyz", []);
        var missingReport = await NodeAcpDoctor.RunAsync(missing, policy);
        missingReport.Healthy.ShouldBeFalse();

        var hangScript = Path.Combine(_tempRoot, "hang_acp.py");
        File.WriteAllText(hangScript, "import time; time.sleep(30)\n");
        var hanging = new LocalAcpAgentConfig("hang", NodeAcpPresetKind.Custom, "Hang", null, "python3", [hangScript]);
        var hangReport = await NodeAcpDoctor.RunAsync(hanging, policy, handshakeTimeout: TimeSpan.FromMilliseconds(400));
        hangReport.Healthy.ShouldBeFalse();
        hangReport.Message.ShouldContain("Timed out");
    }

    [Fact]
    public async Task cli_agent_add_list_doctor_remove_and_ui_bridge_preserve_acp_agents()
    {
        var storage = new NodeStorage(_configDir, _homeDir);
        storage.EnsureConfigDir();
        storage.SavePolicyConfig(new NodePolicyConfig
        {
            WorkspaceRoots = [new NodeWorkspaceRootConfig("myrepo", _workspaceDir)],
        });

        (await Program.AgentAsync(storage, ["add", "mock", "--preset", "custom", "--name", "Mock CLI", "--root", "myrepo", "--command", "python3", "--arg", _mockScriptPath])).ShouldBe(0);
        (await Program.AgentAsync(storage, ["list"])).ShouldBe(0);
        (await Program.AgentAsync(storage, ["doctor", "mock"])).ShouldBe(0);

        // Verify NodeUiBridgeHost preserves AcpAgents and WorkspaceRoots across update_policy.
        var cmds = string.Join('\n',
        [
            JsonSerializer.Serialize(new UiBridgeCommand("update_policy", RequestId: "1", Policy: new NodePolicyConfig { Files = NodeFilesPosture.AllowInRoots, AllowInRoots = [_workspaceDir] }), NodeProtocolJsonContext.Default.UiBridgeCommand),
            JsonSerializer.Serialize(new UiBridgeCommand("shutdown", RequestId: "2"), NodeProtocolJsonContext.Default.UiBridgeCommand),
        ]) + "\n";

        using var input = new StringReader(cmds);
        using var output = new StringWriter();
        await using (var host = new NodeUiBridgeHost(storage, input, output))
        {
            (await host.RunAsync()).ShouldBe(0);
        }

        var reloaded = storage.LoadPolicyConfig(out var warn);
        warn.ShouldBeNull();
        reloaded.AcpAgents.Count.ShouldBe(1);
        reloaded.AcpAgents[0].Slug.ShouldBe("mock");
        reloaded.WorkspaceRoots.Count.ShouldBe(1);

        (await Program.AgentAsync(storage, ["remove", "mock"])).ShouldBe(0);
        storage.LoadPolicyConfig(out _).AcpAgents.Count.ShouldBe(0);
    }

    [Fact]
    public async Task runner_resolves_bound_worktree_via_workspace_executor()
    {
        var gitDir = Path.Combine(_tempRoot, "gitrepo");
        Directory.CreateDirectory(gitDir);
        RunGit(gitDir, "init", "-b", "main");
        RunGit(gitDir, "config", "user.email", "test@example.com");
        RunGit(gitDir, "config", "user.name", "Test");
        File.WriteAllText(Path.Combine(gitDir, "README.md"), "hello\n");
        RunGit(gitDir, "add", ".");
        RunGit(gitDir, "commit", "-m", "init");

        var policy = CreatePolicy(
            roots: [new NodeWorkspaceRootConfig("gitrepo", gitDir)]);
        await using var wsExecutor = new NodeWorkspaceExecutor(policy);
        var runner = new NodeAcpRunner(policy, workspaceExecutor: wsExecutor);

        var args = new AcpTurnStartArgs(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "mock",
            ExistingSessionId: null,
            PromptText: "PWD_TEST",
            FallbackHistorySummary: null,
            BoundRootAlias: "gitrepo",
            BoundMode: WsTargetMode.Worktree,
            WorktreeBranch: "feat/acp-wt",
            WorkspaceKey: "wt-acp-test");

        var req = new NodeToolRequest(
            "call-wt-1",
            NodeToolNames.AcpTurn,
            JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.AcpTurnStartArgs),
            "Mock Agent",
            TimeoutSeconds: 30);

        var resp = await runner.ExecuteTurnAsync(req, _ => Task.CompletedTask, CancellationToken.None);
        resp.Ok.ShouldBeTrue(resp.ErrorMessage);
        var reply = JsonSerializer.Deserialize(resp.Content, NodeProtocolJsonContext.Default.AcpTurnReply)!;
        reply.FinalText.ShouldContain(".meshstead");
        reply.FinalText.ShouldContain("worktrees");
    }

    private static void RunGit(string cwd, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = System.Diagnostics.Process.Start(psi)!;
        proc.WaitForExit();
        proc.ExitCode.ShouldBe(0, $"git {string.Join(' ', args)} failed: {proc.StandardError.ReadToEnd()}");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException("Condition was not met within timeout.");
            await Task.Delay(20);
        }
    }

    private const string MockAcpPythonScript = """
import json, os, sys, threading, time

pending_perms = {}
cancel_marker = None
cancelled = False
lock = threading.Lock()
next_perm_id = 100

def send(obj):
    with lock:
        sys.stdout.write(json.dumps(obj) + "\n")
        sys.stdout.flush()

def ask_permission(title, kind):
    global next_perm_id
    with lock:
        next_perm_id += 1
        pid = next_perm_id
    ev = threading.Event()
    result = {}
    pending_perms[pid] = (ev, result)
    send({
        "jsonrpc": "2.0",
        "id": pid,
        "method": "session/request_permission",
        "params": {
            "toolCall": {"title": title, "kind": kind},
            "options": [
                {"optionId": "opt-once", "name": "Allow once", "kind": "allow_once"},
                {"optionId": "opt-always", "name": "Allow always", "kind": "allow_always"},
                {"optionId": "opt-deny", "name": "Deny", "kind": "reject_once"}
            ]
        }
    })
    ev.wait(timeout=10)
    outcome = result.get("outcome", {})
    if outcome.get("outcome") == "selected":
        return outcome.get("optionId")
    return "cancelled"

def emit_text(text):
    send({
        "jsonrpc": "2.0",
        "method": "session/update",
        "params": {"update": {"sessionUpdate": "agent_message_chunk", "content": {"type": "text", "text": text}}}
    })

def handle_prompt(req_id, prompt_text):
    global cancel_marker, cancelled
    if prompt_text.startswith("HANG_UNTIL_CANCEL:"):
        cancel_marker = prompt_text.split(":", 1)[1]
        emit_text("READY")
        for _ in range(100):
            if cancelled:
                break
            time.sleep(0.05)
        send({"jsonrpc": "2.0", "id": req_id, "result": {"stopReason": "cancelled"}})
        return

    if prompt_text == "HANG_FOREVER":
        emit_text("READY")
        for _ in range(200):
            if cancelled:
                break
            time.sleep(0.05)
        send({"jsonrpc": "2.0", "id": req_id, "result": {"stopReason": "cancelled"}})
        return

    if prompt_text == "PWD_TEST":
        emit_text(f"CWD={os.getcwd()}")
        send({"jsonrpc": "2.0", "id": req_id, "result": {"stopReason": "end_turn"}})
        return

    if prompt_text == "PERM_DOUBLE_TEST":
        o1 = ask_permission("Run first command", "execute")
        o2 = ask_permission("Run second command", "execute")
        emit_text(f"PERM1={o1} PERM2={o2}")
        send({"jsonrpc": "2.0", "id": req_id, "result": {"stopReason": "end_turn"}})
        return

    if prompt_text == "PERM_SINGLE_TEST":
        o1 = ask_permission("Run single command", "execute")
        emit_text(f"PERM1={o1}")
        send({"jsonrpc": "2.0", "id": req_id, "result": {"stopReason": "end_turn"}})
        return

    send({
        "jsonrpc": "2.0",
        "method": "session/update",
        "params": {"update": {"sessionUpdate": "agent_thought_chunk", "content": {"type": "text", "text": "Thinking step"}}}
    })
    send({
        "jsonrpc": "2.0",
        "method": "session/update",
        "params": {"update": {"sessionUpdate": "plan", "entries": [
            {"content": "Step 1", "status": "completed"},
            {"content": "Step 2", "status": "in_progress"}
        ]}}
    })
    send({
        "jsonrpc": "2.0",
        "method": "session/update",
        "params": {"update": {"sessionUpdate": "tool_call", "toolCallId": "tc-1", "title": "read README", "status": "in_progress"}}
    })
    send({
        "jsonrpc": "2.0",
        "method": "session/update",
        "params": {"update": {"sessionUpdate": "tool_call_update", "toolCallId": "tc-1", "status": "completed"}}
    })
    node_env = any(k.startswith("MESHSTEAD_NODE_") for k in os.environ)
    emit_text(f"ECHO:{prompt_text} NODE_ENV_PRESENT={node_env}")
    send({"jsonrpc": "2.0", "id": req_id, "result": {"stopReason": "end_turn"}})

for line in sys.stdin:
    line = line.strip()
    if not line:
        continue
    msg = json.loads(line)
    if "method" not in msg and "id" in msg:
        pid = msg["id"]
        if pid in pending_perms:
            ev, res = pending_perms.pop(pid)
            res.update(msg.get("result", {}))
            ev.set()
        continue

    method = msg.get("method")
    req_id = msg.get("id")
    params = msg.get("params", {})

    if method == "initialize":
        assert params["protocolVersion"] == 1
        assert params["clientCapabilities"]["fs"]["readTextFile"] is False
        assert params["clientCapabilities"]["fs"]["writeTextFile"] is False
        assert params["clientCapabilities"]["terminal"] is False
        send({"jsonrpc": "2.0", "id": req_id, "result": {
            "protocolVersion": 1,
            "agentCapabilities": {"loadSession": True},
            "agentInfo": {"name": "mock-acp"}
        }})
    elif method == "session/load":
        if params.get("sessionId") == "expired-session":
            send({"jsonrpc": "2.0", "id": req_id, "error": {"code": -32001, "message": "Session expired"}})
        else:
            send({"jsonrpc": "2.0", "id": req_id, "result": {}})
    elif method == "session/new":
        send({"jsonrpc": "2.0", "id": req_id, "result": {"sessionId": "new-session-42"}})
    elif method == "session/prompt":
        text = params["prompt"][0]["text"]
        threading.Thread(target=handle_prompt, args=(req_id, text), daemon=True).start()
    elif method == "session/cancel":
        cancelled = True
        if cancel_marker:
            with open(cancel_marker, "w") as f:
                f.write("cancelled")
""";
}

file static class NodePolicyConfigTestExtensions
{
    public static NodePolicyConfig withLanBridge(this NodePolicyConfig cfg) => new()
    {
        Profile = NodeDeviceProfile.LanBridge,
        AcpAgents = [.. cfg.AcpAgents],
    };
}
