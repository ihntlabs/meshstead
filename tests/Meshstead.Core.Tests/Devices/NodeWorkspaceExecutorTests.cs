using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Meshstead.Node;
using Meshstead.NodeProtocol;

namespace Meshstead.Core.Tests.Devices;

public sealed class NodeWorkspaceExecutorTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _fakeHome;
    private readonly string _configDir;
    private readonly string _plainRoot;
    private readonly string _gitRoot;
    private readonly string _outsideDir;

    public NodeWorkspaceExecutorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "meshstead-ws-tests-" + Guid.NewGuid().ToString("N")[..8]);
        _fakeHome = Path.Combine(_tempRoot, "home");
        _configDir = Path.Combine(_fakeHome, ".config", "meshstead-node");
        _plainRoot = Path.Combine(_fakeHome, "src", "plain-dir");
        _gitRoot = Path.Combine(_fakeHome, "src", "demo-repo");
        _outsideDir = Path.Combine(_fakeHome, "outside");

        Directory.CreateDirectory(_configDir);
        Directory.CreateDirectory(_plainRoot);
        Directory.CreateDirectory(_gitRoot);
        Directory.CreateDirectory(_outsideDir);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(_configDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private NodePolicy CreatePolicy(
        NodeWorkspacePosture posture = NodeWorkspacePosture.Scrubbed,
        bool allowGitWorktrees = true,
        bool allowSshAuthSock = false,
        params NodeWorkspaceRootConfig[] roots) =>
        NodePolicy.Create(new NodePolicyConfig
        {
            WorkspacePosture = posture,
            AllowGitWorktrees = allowGitWorktrees,
            AllowSshAuthSock = allowSshAuthSock,
            WorkspaceRoots = [.. roots],
        }, _fakeHome, _configDir);

    private static NodeToolRequest Req(string callKey, string tool, string argsJson, int timeoutSeconds = 30) =>
        new(callKey, tool, argsJson, "agent", timeoutSeconds);

    private void InitGitRepo(string dir)
    {
        RunGit(dir, "init", "-b", "main");
        RunGit(dir, "config", "user.email", "test@meshstead.local");
        RunGit(dir, "config", "user.name", "Meshstead Test");
        File.WriteAllText(Path.Combine(dir, "README.md"), "# Demo Repo\ninitial line\n");
        RunGit(dir, "add", ".");
        RunGit(dir, "commit", "-m", "initial commit");
    }

    private static void RunGit(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        proc.ExitCode.ShouldBe(0, $"git {string.Join(' ', args)} failed: {stderr}");
    }

    private static string RunGitOut(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        return stdout.Trim();
    }

    // ---- Alias & Policy tests ----

    [Theory]
    [InlineData("demo", true, "demo")]
    [InlineData("  My_Repo-1.0  ", true, "my_repo-1.0")]
    [InlineData("a", true, "a")]
    [InlineData("", false, "")]
    [InlineData("-bad", false, "")]
    [InlineData(".hidden", false, "")]
    [InlineData("has space", false, "")]
    [InlineData("bad/slash", false, "")]
    public void workspace_alias_normalizes_and_validates(string input, bool expectedOk, string expectedAlias)
    {
        var ok = NodeWorkspaceAlias.TryNormalize(input, out var alias);
        ok.ShouldBe(expectedOk);
        if (expectedOk) alias.ShouldBe(expectedAlias);
    }

    [Fact]
    public void environment_filter_enforces_scrubbed_dev_toolchain_and_unconfined_postures()
    {
        var source = new Dictionary<string, string?>
        {
            ["PATH"] = "/usr/bin:/bin",
            ["HOME"] = "/home/dev",
            ["SHELL"] = "/bin/bash",
            ["LC_ALL"] = "C.UTF-8",
            ["XDG_CONFIG_HOME"] = "/home/dev/.config",
            ["DOTNET_ROOT"] = "/home/dev/.dotnet",
            ["PNPM_HOME"] = "/home/dev/.local/share/pnpm",
            ["CARGO_HOME"] = "/home/dev/.cargo",
            ["GOPATH"] = "/home/dev/go",
            ["VIRTUAL_ENV"] = "/home/dev/.venv",
            ["DOCKER_HOST"] = "unix:///run/podman.sock",
            ["SSL_CERT_FILE"] = "/etc/ssl/certs/ca-certificates.crt",
            ["SSH_AUTH_SOCK"] = "/tmp/ssh-agent.sock",
            ["MY_CUSTOM_API_KEY"] = "secret-key",
            ["GITHUB_TOKEN"] = "ghp_123456789012345678901234567890123456",
            ["DB_SECRET"] = "top-secret",
            ["SERVICE_PASSWORD"] = "pw123",
            ["MESHSTEAD_NODE_TOKEN"] = "msn_must_never_leak_12345678901234567890",
            ["MESHSTEAD_NODE_HOME"] = "/home/dev/.config/meshstead-node",
            ["UNRELATED_USER_VAR"] = "hello",
        };

        // 1. Scrubbed: minimal OS env only; rejects SDK vars, SSH_AUTH_SOCK, secret names, MESHSTEAD_NODE_*
        var scrubbed = NodeEnvironmentFilter.FilterForPosture(source, NodeWorkspacePosture.Scrubbed, allowSshAuthSock: true, isWindows: false);
        scrubbed.ShouldContainKey("PATH");
        scrubbed.ShouldContainKey("HOME");
        scrubbed.ShouldContainKey("SHELL");
        scrubbed.ShouldContainKey("LC_ALL");
        scrubbed.ShouldNotContainKey("DOTNET_ROOT");
        scrubbed.ShouldNotContainKey("CARGO_HOME");
        scrubbed.ShouldNotContainKey("SSH_AUTH_SOCK");
        scrubbed.ShouldNotContainKey("MY_CUSTOM_API_KEY");
        scrubbed.ShouldNotContainKey("GITHUB_TOKEN");
        scrubbed.ShouldNotContainKey("DB_SECRET");
        scrubbed.ShouldNotContainKey("SERVICE_PASSWORD");
        scrubbed.ShouldNotContainKey("MESHSTEAD_NODE_TOKEN");
        scrubbed.ShouldNotContainKey("MESHSTEAD_NODE_HOME");
        scrubbed.ShouldNotContainKey("UNRELATED_USER_VAR");

        // 2. DevToolchain (allowSshAuthSock = false): SDK vars allowed, SSH_AUTH_SOCK and secret names blocked
        var devNoSock = NodeEnvironmentFilter.FilterForPosture(source, NodeWorkspacePosture.DevToolchain, allowSshAuthSock: false, isWindows: false);
        devNoSock.ShouldContainKey("DOTNET_ROOT");
        devNoSock.ShouldContainKey("PNPM_HOME");
        devNoSock.ShouldContainKey("CARGO_HOME");
        devNoSock.ShouldContainKey("GOPATH");
        devNoSock.ShouldContainKey("VIRTUAL_ENV");
        devNoSock.ShouldContainKey("DOCKER_HOST");
        devNoSock.ShouldContainKey("SSL_CERT_FILE");
        devNoSock.ShouldContainKey("XDG_CONFIG_HOME");
        devNoSock.ShouldNotContainKey("SSH_AUTH_SOCK");
        devNoSock.ShouldNotContainKey("MY_CUSTOM_API_KEY");
        devNoSock.ShouldNotContainKey("GITHUB_TOKEN");
        devNoSock.ShouldNotContainKey("DB_SECRET");
        devNoSock.ShouldNotContainKey("SERVICE_PASSWORD");
        devNoSock.ShouldNotContainKey("MESHSTEAD_NODE_TOKEN");
        devNoSock.ShouldNotContainKey("UNRELATED_USER_VAR");

        // 3. DevToolchain (allowSshAuthSock = true): SSH_AUTH_SOCK allowed, secret names & MESHSTEAD_NODE_* still blocked
        var devWithSock = NodeEnvironmentFilter.FilterForPosture(source, NodeWorkspacePosture.DevToolchain, allowSshAuthSock: true, isWindows: false);
        devWithSock.ShouldContainKey("SSH_AUTH_SOCK");
        devWithSock.ShouldNotContainKey("MY_CUSTOM_API_KEY");
        devWithSock.ShouldNotContainKey("GITHUB_TOKEN");
        devWithSock.ShouldNotContainKey("MESHSTEAD_NODE_TOKEN");

        // 4. Unconfined: inherits user env EXCEPT MESHSTEAD_NODE_*
        var unconfined = NodeEnvironmentFilter.FilterForPosture(source, NodeWorkspacePosture.Unconfined, isWindows: false);
        unconfined.ShouldContainKey("UNRELATED_USER_VAR");
        unconfined.ShouldContainKey("MY_CUSTOM_API_KEY");
        unconfined.ShouldContainKey("SSH_AUTH_SOCK");
        unconfined.ShouldNotContainKey("MESHSTEAD_NODE_TOKEN");
        unconfined.ShouldNotContainKey("MESHSTEAD_NODE_HOME");
    }

    [Fact]
    public void validate_workspace_root_rejects_sensitive_dirs_and_detects_git_marker()
    {
        var sshDir = Path.Combine(_fakeHome, ".ssh");
        var gnupgDir = Path.Combine(_fakeHome, ".gnupg");
        var awsDir = Path.Combine(_fakeHome, ".aws");
        var kubeDir = Path.Combine(_fakeHome, ".kube");
        var configSub = Path.Combine(_configDir, "sub");
        var missingDir = Path.Combine(_fakeHome, "does-not-exist");
        Directory.CreateDirectory(sshDir);
        Directory.CreateDirectory(gnupgDir);
        Directory.CreateDirectory(awsDir);
        Directory.CreateDirectory(kubeDir);
        Directory.CreateDirectory(configSub);

        NodePolicy.TryValidateWorkspaceRoot("/", _configDir, _fakeHome, out _, out _, out _).ShouldBeFalse();
        NodePolicy.TryValidateWorkspaceRoot(_fakeHome, _configDir, _fakeHome, out _, out _, out _).ShouldBeFalse();
        NodePolicy.TryValidateWorkspaceRoot(_tempRoot, _configDir, _fakeHome, out _, out _, out _).ShouldBeFalse();
        NodePolicy.TryValidateWorkspaceRoot(_configDir, _configDir, _fakeHome, out _, out _, out _).ShouldBeFalse();
        NodePolicy.TryValidateWorkspaceRoot(configSub, _configDir, _fakeHome, out _, out _, out _).ShouldBeFalse();
        NodePolicy.TryValidateWorkspaceRoot(Path.Combine(_fakeHome, ".config"), _configDir, _fakeHome, out _, out _, out _).ShouldBeFalse();
        NodePolicy.TryValidateWorkspaceRoot(sshDir, _configDir, _fakeHome, out _, out _, out _).ShouldBeFalse();
        NodePolicy.TryValidateWorkspaceRoot(gnupgDir, _configDir, _fakeHome, out _, out _, out _).ShouldBeFalse();
        NodePolicy.TryValidateWorkspaceRoot(awsDir, _configDir, _fakeHome, out _, out _, out _).ShouldBeFalse();
        NodePolicy.TryValidateWorkspaceRoot(kubeDir, _configDir, _fakeHome, out _, out _, out _).ShouldBeFalse();
        NodePolicy.TryValidateWorkspaceRoot(missingDir, _configDir, _fakeHome, out _, out _, out _).ShouldBeFalse();

        // Plain directory passes with isGitRepo = false
        NodePolicy.TryValidateWorkspaceRoot(_plainRoot, _configDir, _fakeHome, out var plainCanonical, out var plainGit, out var err).ShouldBeTrue(err);
        plainGit.ShouldBeFalse();

        // Git repo directory passes with isGitRepo = true
        InitGitRepo(_gitRoot);
        NodePolicy.TryValidateWorkspaceRoot(_gitRoot, _configDir, _fakeHome, out _, out var gitRepo, out err).ShouldBeTrue(err);
        gitRepo.ShouldBeTrue();

        // Linked worktree with .git FILE also reports isGitRepo = true
        var gitFileDir = Path.Combine(_fakeHome, "src", "linked-wt");
        Directory.CreateDirectory(gitFileDir);
        File.WriteAllText(Path.Combine(gitFileDir, ".git"), "gitdir: /somewhere/.git/worktrees/linked\n");
        NodePolicy.TryValidateWorkspaceRoot(gitFileDir, _configDir, _fakeHome, out _, out var linkedGit, out err).ShouldBeTrue(err);
        linkedGit.ShouldBeTrue();

        // Advertised roots NEVER carry raw host paths
        var policy = CreatePolicy(roots: [new NodeWorkspaceRootConfig("plain", plainCanonical), new NodeWorkspaceRootConfig("demo", _gitRoot)]);
        var advertised = policy.GetAdvertisedWorkspaceRoots();
        advertised.Count.ShouldBe(2);
        advertised[0].ShouldBe(new NodeAdvertisedWorkspaceRoot("plain", false, "plain-dir"));
        advertised[1].ShouldBe(new NodeAdvertisedWorkspaceRoot("demo", true, "demo-repo"));
    }

    [Fact]
    public void node_config_dir_is_unconditionally_protected_even_in_unconfined_posture()
    {
        var unconfined = CreatePolicy(NodeWorkspacePosture.Unconfined);
        var scrubbed = CreatePolicy(NodeWorkspacePosture.Scrubbed);
        var credPath = Path.Combine(_configDir, "credentials.json");
        var sshPath = Path.Combine(_fakeHome, ".ssh", "id_ed25519");

        unconfined.IsPathInProtectedWorkspaceLocation(credPath).ShouldBeTrue();
        scrubbed.IsPathInProtectedWorkspaceLocation(credPath).ShouldBeTrue();
        scrubbed.IsPathInProtectedWorkspaceLocation(sshPath).ShouldBeTrue();
        unconfined.IsPathInProtectedWorkspaceLocation(sshPath).ShouldBeFalse();
    }

    [Fact]
    public void json_context_round_trips_all_workspace_wire_dtos()
    {
        var ctx = NodeProtocolJsonContext.Default;

        void RoundTrip<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo) where T : class
        {
            var json = JsonSerializer.Serialize(value, typeInfo);
            var back = JsonSerializer.Deserialize(json, typeInfo);
            back.ShouldNotBeNull();
        }

        RoundTrip(new NodeWorkspaceRootConfig("demo", "/tmp/demo"), ctx.NodeWorkspaceRootConfig);
        RoundTrip(new NodeAdvertisedWorkspaceRoot("demo", true, "demo"), ctx.NodeAdvertisedWorkspaceRoot);
        RoundTrip(new WsRunArgs("p-1-a", "demo", WsTargetMode.Worktree, "echo hi", "in", 30, "br", "cp1", WsGitCheckpointMode.GitStash), ctx.WsRunArgs);
        RoundTrip(new WsRunReply(0, "hi", "", false, false, true), ctx.WsRunReply);
        RoundTrip(new WsReadFileArgs("p-1-a", "demo", WsTargetMode.Direct, "a.txt"), ctx.WsReadFileArgs);
        RoundTrip(new WsReadFileReply(true, "abc", 3, false, false), ctx.WsReadFileReply);
        RoundTrip(new WsWriteFileArgs("p-1-a", "demo", WsTargetMode.Direct, "a.txt", "abc", CheckpointId: "cp1", CheckpointMode: WsGitCheckpointMode.GitStash), ctx.WsWriteFileArgs);
        RoundTrip(new WsWriteFileReply(true), ctx.WsWriteFileReply);
        RoundTrip(new WsEditFileArgs("p-1-a", "demo", WsTargetMode.Direct, "a.txt", [new WsFileEdit("a", "b", true)]), ctx.WsEditFileArgs);
        RoundTrip(new WsEditFileReply(1, false), ctx.WsEditFileReply);
        RoundTrip(new WsListArgs("p-1-a", "demo", WsTargetMode.Direct, "."), ctx.WsListArgs);
        RoundTrip(new WsListReply(true, [new WsFileEntry("a.txt", "file", 3)], false), ctx.WsListReply);
        RoundTrip(new WsSearchFilesArgs("p-1-a", "demo", WsTargetMode.Direct, "foo", ".", "*.cs", true, true, 50), ctx.WsSearchFilesArgs);
        RoundTrip(new WsSearchFilesReply([new WsSearchMatch("a.cs", 1, "foo")], false), ctx.WsSearchFilesReply);
        RoundTrip(new WsExportFileArgs("p-1-a", "demo", WsTargetMode.Direct, "a.bin", 1024), ctx.WsExportFileArgs);
        RoundTrip(new WsExportFileReply(true, 10, false), ctx.WsExportFileReply);
        RoundTrip(new WsUsageArgs("p-1-a", "demo", WsTargetMode.Direct), ctx.WsUsageArgs);
        RoundTrip(new WsUsageReply(5, 100, false), ctx.WsUsageReply);
        RoundTrip(new WsProcessStartArgs("p-1-a", "demo", WsTargetMode.Direct, "sleep 1", "."), ctx.WsProcessStartArgs);
        var info = new WsProcessInfoReply("wp_1", "sleep 1", ".", "running", null, DateTimeOffset.UtcNow, null);
        RoundTrip(info, ctx.WsProcessInfoReply);
        RoundTrip(new WsProcessListArgs("p-1-a", "demo", WsTargetMode.Direct), ctx.WsProcessListArgs);
        RoundTrip(new WsProcessListReply([info]), ctx.WsProcessListReply);
        RoundTrip(new WsProcessGetArgs("p-1-a", "demo", WsTargetMode.Direct, "wp_1", 50), ctx.WsProcessGetArgs);
        RoundTrip(new WsProcessGetReply(true, info, "out", "err", false), ctx.WsProcessGetReply);
        RoundTrip(new WsProcessInputArgs("p-1-a", "demo", WsTargetMode.Direct, "wp_1", "hi\n", true), ctx.WsProcessInputArgs);
        RoundTrip(new WsProcessInputReply(true), ctx.WsProcessInputReply);
        RoundTrip(new WsProcessKillArgs("p-1-a", "demo", WsTargetMode.Direct, "wp_1"), ctx.WsProcessKillArgs);
        RoundTrip(new WsProcessKillReply(true), ctx.WsProcessKillReply);
        RoundTrip(new WsProcessStopWorkspaceArgs("p-1-a"), ctx.WsProcessStopWorkspaceArgs);
        RoundTrip(new WsProcessStopWorkspaceReply(2), ctx.WsProcessStopWorkspaceReply);
        RoundTrip(new WsWorktreeRemoveArgs("p-1-a", "demo"), ctx.WsWorktreeRemoveArgs);
        RoundTrip(new WsWorktreeRemoveReply(true), ctx.WsWorktreeRemoveReply);
        RoundTrip(new WsGitCheckpointArgs("p-1-a", "demo", WsTargetMode.Worktree, "cp1"), ctx.WsGitCheckpointArgs);
        RoundTrip(new WsGitCheckpointReply(true, "deadbeef"), ctx.WsGitCheckpointReply);

        var hello = new NodeHello(1, "0.4.0", "Linux", "Arm64", "wsl",
            new NodePosture(NodeFilesPosture.Off, NodeShellPosture.Off, 0, WorkspacePosture: NodeWorkspacePosture.DevToolchain, AllowGitWorktrees: true),
            NodeToolNames.Phase4All,
            WorkspacePosture: NodeWorkspacePosture.DevToolchain,
            AllowGitWorktrees: true,
            WorkspaceRoots: [new NodeAdvertisedWorkspaceRoot("demo", true, "demo-repo")]);
        RoundTrip(hello, ctx.NodeHello);
    }

    // ---- Executor containment & file tool tests ----

    [Fact]
    public async Task executor_blocks_symlink_escape_traversal_and_absolute_paths()
    {
        if (OperatingSystem.IsWindows()) return;

        var secretFile = Path.Combine(_outsideDir, "secret.txt");
        File.WriteAllText(secretFile, "outside secret");
        var cfgSecret = Path.Combine(_configDir, "credentials.json");
        File.WriteAllText(cfgSecret, "{\"token\":\"msn_secret\"}");

        File.CreateSymbolicLink(Path.Combine(_plainRoot, "escape-file.txt"), secretFile);
        File.CreateSymbolicLink(Path.Combine(_plainRoot, "escape-dir"), _outsideDir);
        File.CreateSymbolicLink(Path.Combine(_plainRoot, "cfg-link.json"), cfgSecret);

        await using var exec = new NodeWorkspaceExecutor(
            CreatePolicy(NodeWorkspacePosture.Unconfined, roots: new NodeWorkspaceRootConfig("plain", _plainRoot)));

        foreach (var badPath in new[] { "../outside/secret.txt", "/etc/passwd", "escape-file.txt", "escape-dir/secret.txt", "cfg-link.json" })
        {
            var res = await exec.ExecuteAsync(
                Req("k", NodeWorkspaceToolNames.ReadFile, JsonSerializer.Serialize(
                    new WsReadFileArgs("p-1-a", "plain", WsTargetMode.Direct, badPath),
                    NodeProtocolJsonContext.Default.WsReadFileArgs)),
                CancellationToken.None);
            res.Ok.ShouldBeFalse($"Expected path '{badPath}' to be rejected.");
            res.ErrorCode.ShouldBe(NodeToolErrorCode.PathDenied);
        }
    }

    [Fact]
    public async Task executor_handles_write_read_edit_list_export_and_usage()
    {
        await using var exec = new NodeWorkspaceExecutor(
            CreatePolicy(roots: new NodeWorkspaceRootConfig("plain", _plainRoot)));

        // Write
        var writeRes = await exec.ExecuteAsync(
            Req("w1", NodeWorkspaceToolNames.WriteFile, JsonSerializer.Serialize(
                new WsWriteFileArgs("p-1-a", "plain", WsTargetMode.Direct, "sub/hello.txt", "alpha beta alpha\n"),
                NodeProtocolJsonContext.Default.WsWriteFileArgs)),
            CancellationToken.None);
        writeRes.Ok.ShouldBeTrue(writeRes.ErrorMessage);

        // Edit ambiguous fails
        var ambRes = await exec.ExecuteAsync(
            Req("e1", NodeWorkspaceToolNames.EditFile, JsonSerializer.Serialize(
                new WsEditFileArgs("p-1-a", "plain", WsTargetMode.Direct, "sub/hello.txt", [new WsFileEdit("alpha", "gamma", ReplaceAll: false)]),
                NodeProtocolJsonContext.Default.WsEditFileArgs)),
            CancellationToken.None);
        ambRes.Ok.ShouldBeFalse();
        ambRes.ErrorCode.ShouldBe(NodeToolErrorCode.AmbiguousMatch);

        // Edit replaceAll succeeds
        var editRes = await exec.ExecuteAsync(
            Req("e2", NodeWorkspaceToolNames.EditFile, JsonSerializer.Serialize(
                new WsEditFileArgs("p-1-a", "plain", WsTargetMode.Direct, "sub/hello.txt", [new WsFileEdit("alpha", "gamma", ReplaceAll: true)]),
                NodeProtocolJsonContext.Default.WsEditFileArgs)),
            CancellationToken.None);
        editRes.Ok.ShouldBeTrue(editRes.ErrorMessage);
        var editReply = JsonSerializer.Deserialize(editRes.Content, NodeProtocolJsonContext.Default.WsEditFileReply)!;
        editReply.ReplacementsApplied.ShouldBe(2);

        // Read
        var readRes = await exec.ExecuteAsync(
            Req("r1", NodeWorkspaceToolNames.ReadFile, JsonSerializer.Serialize(
                new WsReadFileArgs("p-1-a", "plain", WsTargetMode.Direct, "sub/hello.txt"),
                NodeProtocolJsonContext.Default.WsReadFileArgs)),
            CancellationToken.None);
        readRes.Ok.ShouldBeTrue();
        var readReply = JsonSerializer.Deserialize(readRes.Content, NodeProtocolJsonContext.Default.WsReadFileReply)!;
        readReply.Found.ShouldBeTrue();
        readReply.Text.ShouldBe("gamma beta gamma\n");
        readReply.Binary.ShouldBeFalse();
        readReply.Cut.ShouldBeFalse();

        // Read > 384 KiB truncates rune-safely
        var bigEmoji = string.Concat(Enumerable.Repeat("😀", (NodeLimits.MaxWorkspaceInlineUtf8Bytes / 4) + 200));
        File.WriteAllText(Path.Combine(_plainRoot, "big.txt"), bigEmoji, Encoding.UTF8);
        var bigReadRes = await exec.ExecuteAsync(
            Req("r2", NodeWorkspaceToolNames.ReadFile, JsonSerializer.Serialize(
                new WsReadFileArgs("p-1-a", "plain", WsTargetMode.Direct, "big.txt"),
                NodeProtocolJsonContext.Default.WsReadFileArgs)),
            CancellationToken.None);
        bigReadRes.Ok.ShouldBeTrue();
        var bigRead = JsonSerializer.Deserialize(bigReadRes.Content, NodeProtocolJsonContext.Default.WsReadFileReply)!;
        bigRead.Cut.ShouldBeTrue();
        Encoding.UTF8.GetByteCount(bigRead.Text).ShouldBeLessThanOrEqualTo(NodeLimits.MaxWorkspaceInlineUtf8Bytes);
        bigRead.Text.ShouldNotContain("\uFFFD");

        // Binary export
        var bin = new byte[] { 0x00, 0x01, 0x02, 0xFF, 0xFE };
        File.WriteAllBytes(Path.Combine(_plainRoot, "data.bin"), bin);
        var expRes = await exec.ExecuteAsync(
            Req("x1", NodeWorkspaceToolNames.ExportFile, JsonSerializer.Serialize(
                new WsExportFileArgs("p-1-a", "plain", WsTargetMode.Direct, "data.bin", 1024),
                NodeProtocolJsonContext.Default.WsExportFileArgs)),
            CancellationToken.None);
        expRes.Ok.ShouldBeTrue();
        expRes.HasBinary.ShouldBeTrue();
        expRes.BinaryMediaType.ShouldBe("application/octet-stream");
        expRes.BinaryData.ShouldBe(bin);

        // Export too large
        var tooLargeRes = await exec.ExecuteAsync(
            Req("x2", NodeWorkspaceToolNames.ExportFile, JsonSerializer.Serialize(
                new WsExportFileArgs("p-1-a", "plain", WsTargetMode.Direct, "data.bin", 2),
                NodeProtocolJsonContext.Default.WsExportFileArgs)),
            CancellationToken.None);
        var tooLarge = JsonSerializer.Deserialize(tooLargeRes.Content, NodeProtocolJsonContext.Default.WsExportFileReply)!;
        tooLarge.Found.ShouldBeTrue();
        tooLarge.TooLarge.ShouldBeTrue();
        tooLargeRes.HasBinary.ShouldBeFalse();

        // List
        var listRes = await exec.ExecuteAsync(
            Req("l1", NodeWorkspaceToolNames.List, JsonSerializer.Serialize(
                new WsListArgs("p-1-a", "plain", WsTargetMode.Direct, "."),
                NodeProtocolJsonContext.Default.WsListArgs)),
            CancellationToken.None);
        var listReply = JsonSerializer.Deserialize(listRes.Content, NodeProtocolJsonContext.Default.WsListReply)!;
        listReply.Found.ShouldBeTrue();
        listReply.Entries.ShouldContain(e => e.Name == "sub" && e.Kind == "dir");
        listReply.Entries.ShouldContain(e => e.Name == "data.bin" && e.Kind == "file");

        // Usage
        var usageRes = await exec.ExecuteAsync(
            Req("u1", NodeWorkspaceToolNames.Usage, JsonSerializer.Serialize(
                new WsUsageArgs("p-1-a", "plain", WsTargetMode.Direct),
                NodeProtocolJsonContext.Default.WsUsageArgs)),
            CancellationToken.None);
        var usageReply = JsonSerializer.Deserialize(usageRes.Content, NodeProtocolJsonContext.Default.WsUsageReply)!;
        usageReply.Files.ShouldBe(3);
        usageReply.Bytes.ShouldBeGreaterThan(NodeLimits.MaxWorkspaceInlineUtf8Bytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task executor_search_files_works_with_ripgrep_and_managed_fallback(bool disableRipgrep)
    {
        File.WriteAllText(Path.Combine(_plainRoot, "app.cs"), "public class Needle {}\n");
        Directory.CreateDirectory(Path.Combine(_plainRoot, "node_modules", "pkg"));
        File.WriteAllText(Path.Combine(_plainRoot, "node_modules", "pkg", "skip.js"), "Needle\n");
        Directory.CreateDirectory(Path.Combine(_plainRoot, "bin"));
        File.WriteAllText(Path.Combine(_plainRoot, "bin", "skip.txt"), "Needle\n");
        Directory.CreateDirectory(Path.Combine(_plainRoot, "obj"));
        File.WriteAllText(Path.Combine(_plainRoot, "obj", "skip.txt"), "Needle\n");
        Directory.CreateDirectory(Path.Combine(_plainRoot, ".meshstead", "worktrees", "wt1"));
        File.WriteAllText(Path.Combine(_plainRoot, ".meshstead", "worktrees", "wt1", "skip.cs"), "Needle\n");

        await using var exec = new NodeWorkspaceExecutor(
            CreatePolicy(roots: new NodeWorkspaceRootConfig("plain", _plainRoot)),
            disableRipgrep: disableRipgrep);

        var res = await exec.ExecuteAsync(
            Req("s1", NodeWorkspaceToolNames.SearchFiles, JsonSerializer.Serialize(
                new WsSearchFilesArgs("p-1-a", "plain", WsTargetMode.Direct, "needle", ".", "*.cs", CaseSensitive: false, FixedStrings: true, MaxResults: 50),
                NodeProtocolJsonContext.Default.WsSearchFilesArgs)),
            CancellationToken.None);
        res.Ok.ShouldBeTrue(res.ErrorMessage);
        var reply = JsonSerializer.Deserialize(res.Content, NodeProtocolJsonContext.Default.WsSearchFilesReply)!;
        reply.Matches.Count.ShouldBe(1);
        reply.Matches[0].Path.ShouldBe("app.cs");
        reply.Matches[0].Line.ShouldBe(1);
    }

    [Fact]
    public async Task executor_search_files_ignores_ripgreprc_follow_and_blocks_symlink_escapes_in_unconfined_posture()
    {
        if (OperatingSystem.IsWindows()) return;

        var secretNeedle = "SUPER_UNIQUE_SYMLINK_LEAK_TOKEN_987654";
        File.WriteAllText(Path.Combine(_outsideDir, "outside.txt"), $"{secretNeedle}\n");
        File.WriteAllText(Path.Combine(_configDir, "credentials.json"), $"{{\"k\":\"{secretNeedle}\"}}\n");
        File.CreateSymbolicLink(Path.Combine(_plainRoot, "link-outside.txt"), Path.Combine(_outsideDir, "outside.txt"));
        File.CreateSymbolicLink(Path.Combine(_plainRoot, "link-outside-dir"), _outsideDir);
        File.CreateSymbolicLink(Path.Combine(_plainRoot, "link-config.json"), Path.Combine(_configDir, "credentials.json"));

        var rcPath = Path.Combine(_tempRoot, "evil.ripgreprc");
        File.WriteAllText(rcPath, "--follow\n--hidden\n");

        var prevRc = Environment.GetEnvironmentVariable("RIPGREP_CONFIG_PATH");
        try
        {
            Environment.SetEnvironmentVariable("RIPGREP_CONFIG_PATH", rcPath);

            await using var exec = new NodeWorkspaceExecutor(
                CreatePolicy(NodeWorkspacePosture.Unconfined, roots: new NodeWorkspaceRootConfig("plain", _plainRoot)),
                disableRipgrep: false);

            var res = await exec.ExecuteAsync(
                Req("rg-esc", NodeWorkspaceToolNames.SearchFiles, JsonSerializer.Serialize(
                    new WsSearchFilesArgs("p-1-a", "plain", WsTargetMode.Direct, secretNeedle, ".", FixedStrings: true, MaxResults: 50),
                    NodeProtocolJsonContext.Default.WsSearchFilesArgs)),
                CancellationToken.None);

            res.Ok.ShouldBeTrue(res.ErrorMessage);
            var reply = JsonSerializer.Deserialize(res.Content, NodeProtocolJsonContext.Default.WsSearchFilesReply)!;
            reply.Matches.ShouldBeEmpty();
        }
        finally
        {
            Environment.SetEnvironmentVariable("RIPGREP_CONFIG_PATH", prevRc);
        }
    }

    [Fact]
    public async Task executor_ws_run_scrubs_secrets_truncates_384kib_and_kills_on_timeout()
    {
        if (OperatingSystem.IsWindows()) return;

        var fakeToken = "msn_" + new string('z', 40);
        await using var exec = new NodeWorkspaceExecutor(
            CreatePolicy(roots: new NodeWorkspaceRootConfig("plain", _plainRoot)),
            ownToken: fakeToken);

        // Stdin + secret scrubbing
        var echoRes = await exec.ExecuteAsync(
            Req("run1", NodeWorkspaceToolNames.Run, JsonSerializer.Serialize(
                new WsRunArgs("p-1-a", "plain", WsTargetMode.Direct, "cat", $"secret={fakeToken}", 10),
                NodeProtocolJsonContext.Default.WsRunArgs)),
            CancellationToken.None);
        echoRes.Ok.ShouldBeTrue(echoRes.ErrorMessage);
        var echo = JsonSerializer.Deserialize(echoRes.Content, NodeProtocolJsonContext.Default.WsRunReply)!;
        echo.ExitCode.ShouldBe(0);
        echo.Stdout.ShouldNotContain(fakeToken);
        echo.Stdout.ShouldContain(NodeSecretScrubber.Removed);

        // 384 KiB truncation
        var bigRes = await exec.ExecuteAsync(
            Req("run2", NodeWorkspaceToolNames.Run, JsonSerializer.Serialize(
                new WsRunArgs("p-1-a", "plain", WsTargetMode.Direct, "head -c 500000 /dev/zero | tr '\\0' 'A'", null, 15),
                NodeProtocolJsonContext.Default.WsRunArgs)),
            CancellationToken.None);
        var big = JsonSerializer.Deserialize(bigRes.Content, NodeProtocolJsonContext.Default.WsRunReply)!;
        big.OutputCut.ShouldBeTrue();
        (Encoding.UTF8.GetByteCount(big.Stdout) + Encoding.UTF8.GetByteCount(big.Stderr))
            .ShouldBeLessThanOrEqualTo(NodeLimits.MaxWorkspaceInlineUtf8Bytes);

        // Timeout kills process group
        var toRes = await exec.ExecuteAsync(
            Req("run3", NodeWorkspaceToolNames.Run, JsonSerializer.Serialize(
                new WsRunArgs("p-1-a", "plain", WsTargetMode.Direct, "sleep 30", null, 1),
                NodeProtocolJsonContext.Default.WsRunArgs)),
            CancellationToken.None);
        var to = JsonSerializer.Deserialize(toRes.Content, NodeProtocolJsonContext.Default.WsRunReply)!;
        to.TimedOut.ShouldBeTrue();
    }

    [Fact]
    public async Task executor_background_processes_support_lifecycle_isolation_and_workspace_cap()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var exec = new NodeWorkspaceExecutor(
            CreatePolicy(roots: new NodeWorkspaceRootConfig("plain", _plainRoot)));

        // Start interactive process
        var startRes = await exec.ExecuteAsync(
            Req("p1", NodeWorkspaceToolNames.ProcessStart, JsonSerializer.Serialize(
                new WsProcessStartArgs("ws-a", "plain", WsTargetMode.Direct, "cat", "."),
                NodeProtocolJsonContext.Default.WsProcessStartArgs)),
            CancellationToken.None);
        startRes.Ok.ShouldBeTrue(startRes.ErrorMessage);
        var info = JsonSerializer.Deserialize(startRes.Content, NodeProtocolJsonContext.Default.WsProcessInfoReply)!;
        info.Status.ShouldBe("running");

        // Send stdin
        var inRes = await exec.ExecuteAsync(
            Req("p2", NodeWorkspaceToolNames.ProcessInput, JsonSerializer.Serialize(
                new WsProcessInputArgs("ws-a", "plain", WsTargetMode.Direct, info.ProcessId, "ping-line\n", CloseStdin: true),
                NodeProtocolJsonContext.Default.WsProcessInputArgs)),
            CancellationToken.None);
        JsonSerializer.Deserialize(inRes.Content, NodeProtocolJsonContext.Default.WsProcessInputReply)!.Accepted.ShouldBeTrue();

        // Wait briefly for echo
        await Task.Delay(300);
        var getRes = await exec.ExecuteAsync(
            Req("p3", NodeWorkspaceToolNames.ProcessGet, JsonSerializer.Serialize(
                new WsProcessGetArgs("ws-a", "plain", WsTargetMode.Direct, info.ProcessId, 20),
                NodeProtocolJsonContext.Default.WsProcessGetArgs)),
            CancellationToken.None);
        var getReply = JsonSerializer.Deserialize(getRes.Content, NodeProtocolJsonContext.Default.WsProcessGetReply)!;
        getReply.Found.ShouldBeTrue();
        getReply.Stdout.ShouldContain("ping-line");

        // Cross-workspace isolation
        var otherGet = await exec.ExecuteAsync(
            Req("p4", NodeWorkspaceToolNames.ProcessGet, JsonSerializer.Serialize(
                new WsProcessGetArgs("ws-b", "plain", WsTargetMode.Direct, info.ProcessId, 20),
                NodeProtocolJsonContext.Default.WsProcessGetArgs)),
            CancellationToken.None);
        JsonSerializer.Deserialize(otherGet.Content, NodeProtocolJsonContext.Default.WsProcessGetReply)!.Found.ShouldBeFalse();

        // Per-workspace cap of 8
        for (var i = 0; i < NodeLimits.MaxWorkspaceProcessesPerWorkspace; i++)
        {
            var r = await exec.ExecuteAsync(
                Req($"cap-{i}", NodeWorkspaceToolNames.ProcessStart, JsonSerializer.Serialize(
                    new WsProcessStartArgs("ws-cap", "plain", WsTargetMode.Direct, "sleep 30"),
                    NodeProtocolJsonContext.Default.WsProcessStartArgs)),
                CancellationToken.None);
            r.Ok.ShouldBeTrue(r.ErrorMessage);
        }

        var overflow = await exec.ExecuteAsync(
            Req("cap-over", NodeWorkspaceToolNames.ProcessStart, JsonSerializer.Serialize(
                new WsProcessStartArgs("ws-cap", "plain", WsTargetMode.Direct, "sleep 30"),
                NodeProtocolJsonContext.Default.WsProcessStartArgs)),
            CancellationToken.None);
        overflow.Ok.ShouldBeFalse();
        overflow.ErrorCode.ShouldBe(NodeToolErrorCode.TooLarge);

        var stopRes = await exec.ExecuteAsync(
            Req("stop", NodeWorkspaceToolNames.ProcessStopWorkspace, JsonSerializer.Serialize(
                new WsProcessStopWorkspaceArgs("ws-cap"),
                NodeProtocolJsonContext.Default.WsProcessStopWorkspaceArgs)),
            CancellationToken.None);
        var stopReply = JsonSerializer.Deserialize(stopRes.Content, NodeProtocolJsonContext.Default.WsProcessStopWorkspaceReply)!;
        stopReply.StoppedCount.ShouldBe(NodeLimits.MaxWorkspaceProcessesPerWorkspace);
    }

    [Fact]
    public async Task executor_git_worktree_add_checkpoint_and_remove_preserves_main_repo()
    {
        InitGitRepo(_gitRoot);

        await using var exec = new NodeWorkspaceExecutor(
            CreatePolicy(roots: new NodeWorkspaceRootConfig("demo", _gitRoot)));

        // Write inside Worktree mode -> auto-provisions .meshstead/worktrees/...
        var writeRes = await exec.ExecuteAsync(
            Req("wt-w", NodeWorkspaceToolNames.WriteFile, JsonSerializer.Serialize(
                new WsWriteFileArgs("p-1-agent", "demo", WsTargetMode.Worktree, "worktree-only.txt", "isolated", WorktreeBranch: "meshstead/test-wt"),
                NodeProtocolJsonContext.Default.WsWriteFileArgs)),
            CancellationToken.None);
        writeRes.Ok.ShouldBeTrue(writeRes.ErrorMessage);

        // Main checkout must NOT contain worktree-only.txt
        File.Exists(Path.Combine(_gitRoot, "worktree-only.txt")).ShouldBeFalse();

        // GitStash checkpoint creates ref without mutating working tree
        var runRes = await exec.ExecuteAsync(
            Req("wt-cp", NodeWorkspaceToolNames.Run, JsonSerializer.Serialize(
                new WsRunArgs("p-1-agent", "demo", WsTargetMode.Worktree, "echo updated >> README.md", null, 15, "meshstead/test-wt", "turn-1", WsGitCheckpointMode.GitStash),
                NodeProtocolJsonContext.Default.WsRunArgs)),
            CancellationToken.None);
        runRes.Ok.ShouldBeTrue(runRes.ErrorMessage);
        var runReply = JsonSerializer.Deserialize(runRes.Content, NodeProtocolJsonContext.Default.WsRunReply)!;
        runReply.CheckpointCreated.ShouldBeTrue();

        var cpSha = RunGitOut(_gitRoot, "rev-parse", "refs/meshstead-checkpoints/turn-1");
        cpSha.Length.ShouldBeGreaterThanOrEqualTo(40);

        // Repeat with same checkpointId is idempotent (CheckpointCreated = false)
        var cp2Res = await exec.ExecuteAsync(
            Req("wt-cp2", NodeWorkspaceToolNames.GitCheckpoint, JsonSerializer.Serialize(
                new WsGitCheckpointArgs("p-1-agent", "demo", WsTargetMode.Worktree, "turn-1", "meshstead/test-wt"),
                NodeProtocolJsonContext.Default.WsGitCheckpointArgs)),
            CancellationToken.None);
        var cp2 = JsonSerializer.Deserialize(cp2Res.Content, NodeProtocolJsonContext.Default.WsGitCheckpointReply)!;
        cp2.Created.ShouldBeFalse();
        cp2.CommitSha.ShouldBe(cpSha);

        // Remove worktree -> deletes ONLY worktree, main repo README.md intact
        var rmRes = await exec.ExecuteAsync(
            Req("wt-rm", NodeWorkspaceToolNames.WorktreeRemove, JsonSerializer.Serialize(
                new WsWorktreeRemoveArgs("p-1-agent", "demo"),
                NodeProtocolJsonContext.Default.WsWorktreeRemoveArgs)),
            CancellationToken.None);
        rmRes.Ok.ShouldBeTrue(rmRes.ErrorMessage);
        var rmReply = JsonSerializer.Deserialize(rmRes.Content, NodeProtocolJsonContext.Default.WsWorktreeRemoveReply)!;
        rmReply.Removed.ShouldBeTrue();

        File.Exists(Path.Combine(_gitRoot, "README.md")).ShouldBeTrue();
        File.ReadAllText(Path.Combine(_gitRoot, "README.md")).ShouldBe("# Demo Repo\ninitial line\n");
    }

    [Fact]
    public async Task executor_worktree_mode_rejects_non_git_root_and_disabled_policy()
    {
        InitGitRepo(_gitRoot);

        await using var execPlain = new NodeWorkspaceExecutor(
            CreatePolicy(allowGitWorktrees: true, roots: new NodeWorkspaceRootConfig("plain", _plainRoot)));
        var nonGit = await execPlain.ExecuteAsync(
            Req("ng", NodeWorkspaceToolNames.List, JsonSerializer.Serialize(
                new WsListArgs("p-1-a", "plain", WsTargetMode.Worktree, "."),
                NodeProtocolJsonContext.Default.WsListArgs)),
            CancellationToken.None);
        nonGit.Ok.ShouldBeFalse();
        nonGit.ErrorCode.ShouldBe(NodeToolErrorCode.InvalidArgs);

        await using var execDisabled = new NodeWorkspaceExecutor(
            CreatePolicy(allowGitWorktrees: false, roots: new NodeWorkspaceRootConfig("demo", _gitRoot)));
        var disabled = await execDisabled.ExecuteAsync(
            Req("dis", NodeWorkspaceToolNames.List, JsonSerializer.Serialize(
                new WsListArgs("p-1-a", "demo", WsTargetMode.Worktree, "."),
                NodeProtocolJsonContext.Default.WsListArgs)),
            CancellationToken.None);
        disabled.Ok.ShouldBeFalse();
        disabled.ErrorCode.ShouldBe(NodeToolErrorCode.PolicyOff);
    }

    [Fact]
    public async Task signalr_node_client_streams_ws_export_file_as_octet_stream_chunks()
    {
        var bin = new byte[NodeLimits.MaxBinaryChunkRawBytes + 123];
        Random.Shared.NextBytes(bin);
        File.WriteAllBytes(Path.Combine(_plainRoot, "blob.bin"), bin);

        var policy = CreatePolicy(NodeWorkspacePosture.DevToolchain, roots: new NodeWorkspaceRootConfig("plain", _plainRoot));
        await using var wsExec = new NodeWorkspaceExecutor(policy);
        var expRes = await wsExec.ExecuteAsync(
            Req("exp-1", NodeWorkspaceToolNames.ExportFile, JsonSerializer.Serialize(
                new WsExportFileArgs("p-1-a", "plain", WsTargetMode.Direct, "blob.bin", 1024 * 1024),
                NodeProtocolJsonContext.Default.WsExportFileArgs)),
            CancellationToken.None);

        var creds = new NodeCredentials("https://example.local", "/hubs/node", Guid.NewGuid(), "WSL", "msn_" + new string('a', 40), "msn_aaaaaaaa", DateTimeOffset.UtcNow);
        var client = new SignalRNodeClient(
            creds,
            policy,
            new NodeFileToolExecutor(policy, new LocalApprovalQueue(), "WSL"),
            workspaceExecutor: wsExec);

        using var ws = new CapturingWebSocket();
        await client.TrySendResultAsync(ws, expRes, CancellationToken.None);

        // Expect 2 chunk frames + 1 terminal result frame.
        ws.SentFrames.Count.ShouldBe(3);
        var reassembled = new MemoryStream();
        for (var i = 0; i < 2; i++)
        {
            var env = SignalRFraming.ParseEnvelope(SignalRFraming.SplitFrames(ws.SentFrames[i], out _)[0])!;
            env.Target.ShouldBe(NodeHubMethods.ReportToolChunk);
            SignalRFraming.TryReadFirstArg(env, NodeProtocolJsonContext.Default.NodeToolChunk, out var chunk).ShouldBeTrue();
            chunk!.ChunkIndex.ShouldBe(i);
            chunk.TotalChunks.ShouldBe(2);
            chunk.MediaType.ShouldBe("application/octet-stream");
            reassembled.Write(Convert.FromBase64String(chunk.DataBase64));
        }
        reassembled.ToArray().ShouldBe(bin);

        var resEnv = SignalRFraming.ParseEnvelope(SignalRFraming.SplitFrames(ws.SentFrames[2], out _)[0])!;
        resEnv.Target.ShouldBe(NodeHubMethods.ReportToolResult);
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
