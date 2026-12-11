using Meshstead.Agent.Subagents;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Tools.Subagents;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Core.Tests.Subagents;

public class SubagentWorktreeTests
{
    private static TurnContext MakeContext(string? workspaceSubdir = null)
    {
        var speaker = new PersonId(Guid.NewGuid());
        return new TurnContext(
            new OrgId(Guid.NewGuid()),
            new RoomId(Guid.NewGuid()),
            new ThreadId(Guid.NewGuid()),
            speaker,
            new HashSet<PersonId> { speaker },
            new AgentId("coder"),
            null,
            [new Initiator(InitiatorKind.Person, speaker.ToString())],
            new TurnId(Guid.NewGuid()),
            WorkspaceSubdir: workspaceSubdir);
    }

    [Fact]
    public void sanitize_branch_name_enforces_meshstead_prefix_and_safe_characters()
    {
        var runId = Guid.Parse("12345678-90ab-cdef-1234-567890abcdef");

        SubagentWorktreeManager.SanitizeBranchName(null, runId).ShouldBe("meshstead/sub-12345678");
        SubagentWorktreeManager.SanitizeBranchName("   ", runId).ShouldBe("meshstead/sub-12345678");
        SubagentWorktreeManager.SanitizeBranchName("fix/auth bug", runId).ShouldBe("meshstead/fix/auth-bug");
        SubagentWorktreeManager.SanitizeBranchName("meshstead/feat-x", runId).ShouldBe("meshstead/feat-x");
        SubagentWorktreeManager.SanitizeBranchName("refs/heads/feat/y", runId).ShouldBe("meshstead/feat/y");

        var nasty = SubagentWorktreeManager.SanitizeBranchName("-leading/../a//b@{0}.lock\n\r;rm", runId);
        nasty.ShouldStartWith("meshstead/");
        nasty.ShouldNotContain("..");
        nasty.ShouldNotContain("//");
        nasty.ShouldNotContain("@{");
        nasty.ShouldNotContain(".lock");
        nasty.ShouldNotContain("\n");
        nasty.ShouldNotContain("\r");
        nasty["meshstead/".Length..].ShouldNotStartWith("-");
    }

    [Fact]
    public void workspaces_resolve_path_scopes_inside_subdir_and_rejects_traversal()
    {
        var subdir = ".meshstead/worktrees/1234567890abcdef1234567890abcdef";
        var ctx = MakeContext(subdir);
        var plainCtx = MakeContext(null);

        Workspaces.ResolvePath(plainCtx, "src/app.ts").ShouldBe("src/app.ts");
        Workspaces.ResolvePath(ctx, ".").ShouldBe(subdir);
        Workspaces.ResolvePath(ctx, "src/app.ts").ShouldBe($"{subdir}/src/app.ts");

        Should.Throw<ArgumentException>(() => Workspaces.ResolvePath(ctx, "../secret"));
        Should.Throw<ArgumentException>(() => Workspaces.ResolvePath(ctx, "a/../../secret"));
        Should.Throw<ArgumentException>(() => Workspaces.ResolvePath(ctx, "/etc/passwd"));
        Should.Throw<ArgumentException>(() => Workspaces.ResolvePath(ctx, "~/id_rsa"));
        Should.Throw<ArgumentException>(() => Workspaces.ResolvePath(ctx, "a\\b"));
        Should.Throw<ArgumentException>(() => Workspaces.ResolvePath(MakeContext("../escape"), "file.txt"));
    }

    [Fact]
    public void command_run_checks_dangerous_commands_before_applying_cd_preamble()
    {
        var ctx = MakeContext(".meshstead/worktrees/1234567890abcdef1234567890abcdef");
        var original = "rm -rf /\necho done";

        DangerousCommands.Check(original).ShouldNotBeEmpty();

        var wrapped = CommandRun.ApplyWorkspaceSubdir(original, ctx);
        wrapped.ShouldBe("cd -- '.meshstead/worktrees/1234567890abcdef1234567890abcdef' || exit 97\nrm -rf /\necho done");

        // Without WorkspaceSubdir, command is unchanged.
        CommandRun.ApplyWorkspaceSubdir(original, MakeContext(null)).ShouldBe(original);
    }

    [Fact]
    public void pr_url_validation_requires_https_no_userinfo_and_matching_git_host()
    {
        string[] hosts = ["github.com", "gitlab.com"];

        SubagentWorktreeManager.TryParsePrUrl("https://github.com/org/repo/pull/42", hosts, out var url1, out var num1).ShouldBeTrue();
        url1.ShouldBe("https://github.com/org/repo/pull/42");
        num1.ShouldBe(42);

        SubagentWorktreeManager.TryParsePrUrl("https://gitlab.com/group/sub/repo/-/merge_requests/17", hosts, out var url2, out var num2).ShouldBeTrue();
        url2.ShouldBe("https://gitlab.com/group/sub/repo/-/merge_requests/17");
        num2.ShouldBe(17);

        // Reject http://, userinfo, non-matching host, custom port, non-PR paths
        SubagentWorktreeManager.TryParsePrUrl("http://github.com/org/repo/pull/42", hosts, out _, out _).ShouldBeFalse();
        SubagentWorktreeManager.TryParsePrUrl("https://user:pass@github.com/org/repo/pull/42", hosts, out _, out _).ShouldBeFalse();
        SubagentWorktreeManager.TryParsePrUrl("https://evil.example/org/repo/pull/42", hosts, out _, out _).ShouldBeFalse();
        SubagentWorktreeManager.TryParsePrUrl("https://github.com:8443/org/repo/pull/42", hosts, out _, out _).ShouldBeFalse();
        SubagentWorktreeManager.TryParsePrUrl("https://github.com/org/repo/issues/42", hosts, out _, out _).ShouldBeFalse();
    }

    [Fact]
    public void pr_url_extraction_never_extracts_from_withheld_or_unusable_calls()
    {
        var orgId = new OrgId(Guid.NewGuid());
        var alice = new PersonId(Guid.NewGuid());
        var bob = new PersonId(Guid.NewGuid());
        var orgSnapshot = new OrgSnapshot(
            orgId,
            new Dictionary<PersonId, OrgRole>
            {
                [alice] = OrgRole.Member,
                [bob] = OrgRole.Member,
            },
            new Dictionary<RoomId, IReadOnlySet<PersonId>>());
        var audience = new HashSet<PersonId> { alice };

        var run = new SubagentRun
        {
            Id = Guid.NewGuid(),
            Steps =
            [
                new SubagentStep
                {
                    Step = 1,
                    Calls =
                    [
                        new SubagentCall
                        {
                            CallId = "c1",
                            Tool = "terminal",
                            Outcome = ToolOutcome.Succeeded,
                            Withheld = true,
                            Scope = Scope.Person(alice).ToString(),
                            Content = "Created https://github.com/org/repo/pull/99",
                        },
                        new SubagentCall
                        {
                            CallId = "c2",
                            Tool = "terminal",
                            Outcome = ToolOutcome.Succeeded,
                            Withheld = false,
                            Scope = Scope.Person(bob).ToString(),
                            Content = "Created https://github.com/org/repo/pull/100",
                        },
                    ],
                },
            ],
        };

        SubagentWorktreeManager.ExtractPrFromRun(run, ["github.com"], audience, orgSnapshot).ShouldBeNull();

        run.Steps[0].Calls.Add(new SubagentCall
        {
            CallId = "c3",
            Tool = "terminal",
            Outcome = ToolOutcome.Succeeded,
            Withheld = false,
            Scope = Scope.Person(alice).ToString(),
            Content = "Opened PR: https://github.com/org/repo/pull/101.",
        });

        var extracted = SubagentWorktreeManager.ExtractPrFromRun(run, ["github.com"], audience, orgSnapshot);
        extracted.ShouldBe(("https://github.com/org/repo/pull/101", 101));
    }

    [Fact]
    public async Task probe_and_cleanup_prune_only_when_clean_and_never_request_checkpoints()
    {
        var sandbox = new FakeSandboxClient();
        var mgr = new SubagentWorktreeManager(sandbox, TimeProvider.System, NullLogger<SubagentWorktreeManager>.Instance);
        var runId = Guid.NewGuid();
        var run = new SubagentRun
        {
            Id = runId,
            Git = new SubagentGitStatus
            {
                Branch = "meshstead/sub-test",
                BaseBranch = "main",
                WorktreePath = SubagentWorktreeManager.WorktreeRelativePath(runId),
            },
        };

        sandbox.NextStdout = "meshstead/sub-test\n0\n0\n";
        await mgr.ProbeStatusAsync("ws-1", run, null, null, CancellationToken.None);
        run.Git.CommitsAhead.ShouldBe(0);
        run.Git.DirtyFiles.ShouldBe(0);
        sandbox.Requests.ShouldAllBe(r => r.Checkpoint == null);

        // Clean -> cleanup runs
        await mgr.CleanupIfCleanAsync("ws-1", run, CancellationToken.None);
        sandbox.Requests.Count.ShouldBe(2);
        sandbox.Requests[1].Command.ShouldContain("git worktree remove");

        // Dirty -> cleanup skips
        run.Git.DirtyFiles = 2;
        await mgr.CleanupIfCleanAsync("ws-1", run, CancellationToken.None);
        sandbox.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public void build_clean_prompt_puts_git_branch_in_task_message_not_system_head()
    {
        var run = new SubagentRun
        {
            Id = Guid.NewGuid(),
            TargetAgentId = "coder",
            ParentAgentId = "jules",
            Depth = 1,
            MaxDepth = 2,
            MaxSteps = 6,
            TaskPrompt = "Fix the bug.",
            Git = new SubagentGitStatus
            {
                Branch = "meshstead/fix-bug",
                BaseBranch = "main",
                WorktreePath = ".meshstead/worktrees/abc",
            },
        };
        var agent = new AgentDefinition { Id = "coder", DisplayName = "Coder", OrgId = Guid.NewGuid() };

        var messages = RunSubagentStepHandler.BuildCleanPrompt(run, agent, "Org", [], false, false);
        messages[0].Text.ShouldNotContain("meshstead/fix-bug");
        messages[0].Text.ShouldNotContain(".meshstead/worktrees/abc");
        messages[1].Text.ShouldContain("meshstead/fix-bug");
        messages[1].Text.ShouldContain(".meshstead/worktrees/abc");
    }

    private sealed class FakeSandboxClient : ISandboxClient
    {
        public List<RunRequest> Requests { get; } = [];
        public string NextStdout { get; set; } = "";

        public Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(new RunResult(0, NextStdout, "", RunEnd.Exited, false, CheckpointState.None));
        }

        public Task<FileContent?> ReadFileAsync(string workspace, string path, CancellationToken ct) => throw new NotImplementedException();
        public Task<WriteFileResult> WriteFileAsync(string workspace, string path, WriteFileRequest request, CancellationToken ct) => throw new NotImplementedException();
        public Task<FileListing?> ListAsync(string workspace, string path, CancellationToken ct) => throw new NotImplementedException();
        public Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct) => throw new NotImplementedException();
        public Task<SandboxStatus> StatusAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<SandboxExport?> ExportAsync(string workspace, string path, long maxBytes, CancellationToken ct) => throw new NotImplementedException();
        public Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct) => throw new NotImplementedException();
        public Task<SandboxZip> ZipAsync(string workspace, CancellationToken ct) => throw new NotImplementedException();
        public Task StopAsync(string workspace, CancellationToken ct) => throw new NotImplementedException();
        public Task DeleteWorkspaceAsync(string workspace, CancellationToken ct) => throw new NotImplementedException();
        public Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct) => throw new NotImplementedException();
    }
}
