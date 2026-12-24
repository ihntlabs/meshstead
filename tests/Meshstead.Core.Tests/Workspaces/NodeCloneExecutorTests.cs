using System.Diagnostics;
using System.Text.Json;
using Meshstead.Node;
using Meshstead.NodeProtocol;

namespace Meshstead.Core.Tests.WorkspaceBindings;

public sealed class NodeCloneExecutorTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _fakeHome;
    private readonly string _configDir;
    private readonly string _gitRoot;
    private readonly string _plainRoot;

    public NodeCloneExecutorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "meshstead-clone-tests-" + Guid.NewGuid().ToString("N")[..8]);
        _fakeHome = Path.Combine(_tempRoot, "home");
        _configDir = Path.Combine(_fakeHome, ".config", "meshstead-node");
        _gitRoot = Path.Combine(_fakeHome, "src", "demo-repo");
        _plainRoot = Path.Combine(_fakeHome, "src", "plain-dir");

        Directory.CreateDirectory(_configDir);
        Directory.CreateDirectory(_gitRoot);
        Directory.CreateDirectory(_plainRoot);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(_configDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        InitGitRepo(_gitRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private NodePolicy CreatePolicy(bool allowGitClones = true, bool cloneOnly = false) =>
        NodePolicy.Create(new NodePolicyConfig
        {
            AllowGitClones = allowGitClones,
            CloneOnly = cloneOnly,
            AllowGitWorktrees = true,
            WorkspaceRoots =
            [
                new NodeWorkspaceRootConfig("demo", _gitRoot),
                new NodeWorkspaceRootConfig("plain", _plainRoot),
            ],
        }, _fakeHome, _configDir);

    private static NodeToolRequest Req(string key, string tool, string argsJson) =>
        new(key, tool, argsJson, "agent", 30);

    private static void InitGitRepo(string dir)
    {
        RunGit(dir, "init", "-b", "main");
        RunGit(dir, "config", "user.email", "test@meshstead.local");
        RunGit(dir, "config", "user.name", "Meshstead Test");
        File.WriteAllText(Path.Combine(dir, "README.md"), "# Demo Repo\noriginal content\n");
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

    [Fact]
    public async Task CloneOnly_HardRefusesDirectWorktreeAndWorktreeRemove()
    {
        await using var exec = new NodeWorkspaceExecutor(CreatePolicy(allowGitClones: true, cloneOnly: true));

        var directRes = await exec.ExecuteAsync(
            Req("d1", NodeWorkspaceToolNames.ReadFile, JsonSerializer.Serialize(
                new WsReadFileArgs("ws-1", "demo", WsTargetMode.Direct, "README.md"),
                NodeProtocolJsonContext.Default.WsReadFileArgs)),
            CancellationToken.None);
        directRes.Ok.ShouldBeFalse();
        directRes.ErrorCode.ShouldBe(NodeToolErrorCode.PolicyOff);

        var wtRes = await exec.ExecuteAsync(
            Req("w1", NodeWorkspaceToolNames.ReadFile, JsonSerializer.Serialize(
                new WsReadFileArgs("ws-1", "demo", WsTargetMode.Worktree, "README.md"),
                NodeProtocolJsonContext.Default.WsReadFileArgs)),
            CancellationToken.None);
        wtRes.Ok.ShouldBeFalse();
        wtRes.ErrorCode.ShouldBe(NodeToolErrorCode.PolicyOff);

        var wtRmRes = await exec.ExecuteAsync(
            Req("wr1", NodeWorkspaceToolNames.WorktreeRemove, JsonSerializer.Serialize(
                new WsWorktreeRemoveArgs("ws-1", "demo"),
                NodeProtocolJsonContext.Default.WsWorktreeRemoveArgs)),
            CancellationToken.None);
        wtRmRes.Ok.ShouldBeFalse();
        wtRmRes.ErrorCode.ShouldBe(NodeToolErrorCode.PolicyOff);
    }

    [Fact]
    public async Task CloneMode_RefusesWhenPolicyDisabledOrNotGitRepo()
    {
        await using var disabledExec = new NodeWorkspaceExecutor(CreatePolicy(allowGitClones: false, cloneOnly: false));
        var offRes = await disabledExec.ExecuteAsync(
            Req("c1", NodeWorkspaceToolNames.List, JsonSerializer.Serialize(
                new WsListArgs("ws-1", "demo", WsTargetMode.Clone, "."),
                NodeProtocolJsonContext.Default.WsListArgs)),
            CancellationToken.None);
        offRes.Ok.ShouldBeFalse();
        offRes.ErrorCode.ShouldBe(NodeToolErrorCode.PolicyOff);

        await using var enabledExec = new NodeWorkspaceExecutor(CreatePolicy(allowGitClones: true, cloneOnly: false));
        var nonGitRes = await enabledExec.ExecuteAsync(
            Req("c2", NodeWorkspaceToolNames.List, JsonSerializer.Serialize(
                new WsListArgs("ws-1", "plain", WsTargetMode.Clone, "."),
                NodeProtocolJsonContext.Default.WsListArgs)),
            CancellationToken.None);
        nonGitRes.Ok.ShouldBeFalse();
        nonGitRes.ErrorCode.ShouldBe(NodeToolErrorCode.InvalidArgs);
    }

    [Fact]
    public async Task CloneMode_CreatesIsolatedClone_LeavesLiveTreeUntouched_AndRemovesCleanly()
    {
        const string wsKey = "p-user-codex";
        const string branch = "meshstead/clone-demo";
        var slug = NodeClonePaths.BuildCloneSlug("demo", wsKey);
        var expectedCloneDir = Path.Combine(NodeClonePaths.ResolveClonesRootPath(_fakeHome), slug);

        await using var exec = new NodeWorkspaceExecutor(CreatePolicy(allowGitClones: true, cloneOnly: true));

        // 1. Write file into isolated clone.
        var writeRes = await exec.ExecuteAsync(
            Req("cw1", NodeWorkspaceToolNames.WriteFile, JsonSerializer.Serialize(
                new WsWriteFileArgs(wsKey, "demo", WsTargetMode.Clone, "AGENT_ONLY.txt", "isolated", WorktreeBranch: branch),
                NodeProtocolJsonContext.Default.WsWriteFileArgs)),
            CancellationToken.None);
        writeRes.Ok.ShouldBeTrue(writeRes.ErrorMessage);

        Directory.Exists(expectedCloneDir).ShouldBeTrue();
        Directory.Exists(Path.Combine(expectedCloneDir, ".git")).ShouldBeTrue();
        RunGitOut(expectedCloneDir, "branch", "--show-current").ShouldBe(branch);
        File.ReadAllText(Path.Combine(expectedCloneDir, "AGENT_ONLY.txt")).ShouldBe("isolated");

        // User's live repo working tree is untouched.
        File.Exists(Path.Combine(_gitRoot, "AGENT_ONLY.txt")).ShouldBeFalse();
        RunGitOut(_gitRoot, "branch", "--show-current").ShouldBe("main");
        RunGitOut(_gitRoot, "status", "--porcelain").ShouldBeEmpty();

        // 2. Subsequent read reuses existing clone idempotently.
        var readRes = await exec.ExecuteAsync(
            Req("cr1", NodeWorkspaceToolNames.ReadFile, JsonSerializer.Serialize(
                new WsReadFileArgs(wsKey, "demo", WsTargetMode.Clone, "AGENT_ONLY.txt", WorktreeBranch: branch),
                NodeProtocolJsonContext.Default.WsReadFileArgs)),
            CancellationToken.None);
        readRes.Ok.ShouldBeTrue(readRes.ErrorMessage);
        var readReply = JsonSerializer.Deserialize(readRes.Content, NodeProtocolJsonContext.Default.WsReadFileReply)!;
        readReply.Found.ShouldBeTrue();
        readReply.Text.ShouldBe("isolated");

        // 3. Remove clone via ws_clone_remove.
        var rmRes = await exec.ExecuteAsync(
            Req("rm1", NodeWorkspaceToolNames.CloneRemove, JsonSerializer.Serialize(
                new WsCloneRemoveArgs(wsKey, "demo"),
                NodeProtocolJsonContext.Default.WsCloneRemoveArgs)),
            CancellationToken.None);
        rmRes.Ok.ShouldBeTrue(rmRes.ErrorMessage);
        var rmReply = JsonSerializer.Deserialize(rmRes.Content, NodeProtocolJsonContext.Default.WsCloneRemoveReply)!;
        rmReply.Removed.ShouldBeTrue();
        Directory.Exists(expectedCloneDir).ShouldBeFalse();
        Directory.Exists(_gitRoot).ShouldBeTrue();
        File.Exists(Path.Combine(_gitRoot, "README.md")).ShouldBeTrue();

        // 4. Second remove is a clean no-op (Removed = false).
        var rmAgain = await exec.ExecuteAsync(
            Req("rm2", NodeWorkspaceToolNames.CloneRemove, JsonSerializer.Serialize(
                new WsCloneRemoveArgs(wsKey, "demo"),
                NodeProtocolJsonContext.Default.WsCloneRemoveArgs)),
            CancellationToken.None);
        rmAgain.Ok.ShouldBeTrue();
        JsonSerializer.Deserialize(rmAgain.Content, NodeProtocolJsonContext.Default.WsCloneRemoveReply)!.Removed.ShouldBeFalse();
    }

    [Fact]
    public async Task CloneRemove_RefusesSymlinkDirectory()
    {
        const string wsKey = "p-sym-codex";
        var clonesRoot = NodeClonePaths.ResolveClonesRootPath(_fakeHome);
        Directory.CreateDirectory(clonesRoot);
        var victimDir = Path.Combine(_tempRoot, "victim");
        Directory.CreateDirectory(victimDir);
        File.WriteAllText(Path.Combine(victimDir, "keep.txt"), "do not delete");

        var slug = NodeClonePaths.BuildCloneSlug("demo", wsKey);
        var symlinkPath = Path.Combine(clonesRoot, slug);
        Directory.CreateSymbolicLink(symlinkPath, victimDir);

        await using var exec = new NodeWorkspaceExecutor(CreatePolicy(allowGitClones: true, cloneOnly: true));
        var rmRes = await exec.ExecuteAsync(
            Req("sym-rm", NodeWorkspaceToolNames.CloneRemove, JsonSerializer.Serialize(
                new WsCloneRemoveArgs(wsKey, "demo"),
                NodeProtocolJsonContext.Default.WsCloneRemoveArgs)),
            CancellationToken.None);
        rmRes.Ok.ShouldBeFalse();
        rmRes.ErrorCode.ShouldBe(NodeToolErrorCode.PathDenied);
        File.Exists(Path.Combine(victimDir, "keep.txt")).ShouldBeTrue();
    }
}
