using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Subagents;
using Meshstead.Tools.Git;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools.Subagents;

/// <summary>
/// Manages per-run Git worktrees (<c>.meshstead/worktrees/&lt;runId&gt;</c>) inside a shared sandbox workspace:
/// branch sanitization, idempotent worktree creation with <c>.git/*.lock</c> retry, read-only status probing,
/// strict PR URL extraction, and clean-worktree pruning on completion.
/// </summary>
public sealed partial class SubagentWorktreeManager(
    ISandboxClient sandbox,
    TimeProvider clock,
    ILogger<SubagentWorktreeManager> logger,
    GitProviderCatalog? gitProviders = null) : ISubagentWorktreeManager
{
    public const string WorktreesRoot = ".meshstead/worktrees";
    public const string BranchPrefix = "meshstead/";
    public const int ProbeIntervalSteps = ISubagentWorktreeManager.ProbeIntervalSteps;

    private static readonly TimeSpan[] LockRetryDelays =
    [
        TimeSpan.FromMilliseconds(150),
        TimeSpan.FromMilliseconds(350),
        TimeSpan.FromMilliseconds(750),
    ];

    [GeneratedRegex(@"https://[^\s<>""'`\)\]]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HttpsUrlRegex();

    /// <summary>
    /// Server-derived worktree directory relative to the workspace root. Never derived from branch names.
    /// </summary>
    public static string WorktreeRelativePath(Guid runId) => $"{WorktreesRoot}/{runId:N}";

    /// <summary>
    /// Sanitizes an optional requested branch name under the <c>meshstead/</c> prefix.
    /// Allows only <c>[A-Za-z0-9._/-]</c>, rejects leading <c>-</c>, <c>..</c>, <c>//</c>, <c>@{</c>, <c>.lock</c>,
    /// and control characters, and falls back to <c>meshstead/sub-{runId:N}[..8]</c>.
    /// </summary>
    public static string SanitizeBranchName(string? requested, Guid runId)
    {
        var fallbackSuffix = $"sub-{runId.ToString("N")[..8]}";
        if (string.IsNullOrWhiteSpace(requested))
            return BranchPrefix + fallbackSuffix;

        var raw = requested.Trim();
        if (raw.StartsWith("refs/heads/", StringComparison.OrdinalIgnoreCase))
            raw = raw["refs/heads/".Length..];
        if (raw.StartsWith(BranchPrefix, StringComparison.OrdinalIgnoreCase))
            raw = raw[BranchPrefix.Length..];

        raw = raw.Replace("@{", "-", StringComparison.Ordinal);

        var cleaned = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '/' or '-')
                cleaned.Append(ch);
            else if (!char.IsControl(ch))
                cleaned.Append('-');
        }

        var normalized = cleaned.ToString();
        while (normalized.Contains("..", StringComparison.Ordinal))
            normalized = normalized.Replace("..", ".", StringComparison.Ordinal);
        while (normalized.Contains("//", StringComparison.Ordinal))
            normalized = normalized.Replace("//", "/", StringComparison.Ordinal);
        normalized = normalized.Replace(".lock", "-lock", StringComparison.OrdinalIgnoreCase);

        var segments = new List<string>();
        foreach (var part in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var seg = part.Trim('.', '-');
            while (seg.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                seg = seg[..^".lock".Length].TrimEnd('.', '-');
            if (seg.Length > 0)
                segments.Add(seg);
        }

        var suffix = string.Join('/', segments);
        if (suffix.Length == 0)
            suffix = fallbackSuffix;
        if (suffix.Length > 100)
            suffix = suffix[..100].TrimEnd('/', '.', '-');
        if (suffix.Length == 0)
            suffix = fallbackSuffix;

        return BranchPrefix + suffix;
    }

    public Task<(bool Ok, string? Error)> EnsureWorktreeAsync(TurnContext ctx, SubagentRun run, CancellationToken ct) =>
        EnsureWorktreeAsync(Workspaces.For(ctx).Key, run, ct);

    /// <summary>
    /// Ensures the worktree for <paramref name="run"/> exists in <paramref name="workspaceKey"/>,
    /// reusing an existing worktree on resume/crash recovery and retrying <c>.git/*.lock</c> contention.
    /// </summary>
    public async Task<(bool Ok, string? Error)> EnsureWorktreeAsync(
        string workspaceKey,
        SubagentRun run,
        CancellationToken ct)
    {
        var worktreePath = WorktreeRelativePath(run.Id);
        var branch = SanitizeBranchName(run.Git?.Branch, run.Id);

        for (var attempt = 0; attempt <= LockRetryDelays.Length; attempt++)
        {
            var script = BuildEnsureScript(worktreePath, branch, run.Id);
            RunResult result;
            try
            {
                result = await sandbox.RunAsync(
                    workspaceKey,
                    new RunRequest(script, Stdin: null, TimeoutSeconds: 30, Checkpoint: null, CommandSeconds: 25),
                    ct);
            }
            catch (SandboxUnavailableException e)
            {
                return (false, e.Message);
            }

            if (result.ExitCode == 0)
            {
                var lines = (result.Stdout ?? "")
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var resolvedBranch = lines.Length > 0 && !string.IsNullOrWhiteSpace(lines[0]) ? lines[0] : branch;
                var baseBranch = lines.Length > 1 && !string.IsNullOrWhiteSpace(lines[1]) ? lines[1] : "HEAD";

                run.Git = new SubagentGitStatus
                {
                    Branch = resolvedBranch,
                    BaseBranch = baseBranch,
                    WorktreePath = worktreePath,
                    CommitsAhead = run.Git?.CommitsAhead ?? 0,
                    DirtyFiles = run.Git?.DirtyFiles ?? 0,
                    PrUrl = run.Git?.PrUrl,
                    PrNumber = run.Git?.PrNumber,
                    UpdatedAt = clock.GetUtcNow(),
                };
                return (true, null);
            }

            var combined = $"{result.Stdout}\n{result.Stderr}";
            if (combined.Contains("NOT_A_GIT_REPO", StringComparison.Ordinal))
                return (false, "Workspace is not a Git repository; cannot create a subagent worktree.");

            var isLockContention = combined.Contains(".lock", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("cannot lock ref", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("Unable to create", StringComparison.OrdinalIgnoreCase);

            if (isLockContention && attempt < LockRetryDelays.Length)
            {
                logger.LogDebug("Git lock contention creating worktree for run {RunId} (attempt {Attempt}); retrying.", run.Id, attempt + 1);
                await Task.Delay(LockRetryDelays[attempt], clock, ct);
                continue;
            }

            var detail = string.IsNullOrWhiteSpace(result.Stderr) ? result.Stdout : result.Stderr;
            return (false, $"Failed to create Git worktree: {Truncate(detail.Trim(), 300)}");
        }

        return (false, "Failed to create Git worktree after retrying lock contention.");
    }

    public Task ProbeStatusAsync(
        TurnContext ctx,
        SubagentRun run,
        IReadOnlyList<SubagentStepRecord> steps,
        IReadOnlySet<PersonId>? audience,
        OrgSnapshot? orgSnapshot,
        CancellationToken ct) =>
        ProbeStatusAsync(Workspaces.For(ctx).Key, run, steps, audience, orgSnapshot, ct);

    /// <summary>
    /// Runs a single read-only probe command (with no checkpoint/baseline) to refresh commits ahead,
    /// dirty file count, current branch, and extracts any verified PR URL from usable tool outputs.
    /// </summary>
    public async Task ProbeStatusAsync(
        string workspaceKey,
        SubagentRun run,
        IReadOnlyList<SubagentStepRecord> steps,
        IReadOnlySet<PersonId>? audience,
        OrgSnapshot? orgSnapshot,
        CancellationToken ct)
    {
        if (run.Git is not { } git || string.IsNullOrWhiteSpace(git.WorktreePath))
            return;

        var baseRef = string.IsNullOrWhiteSpace(git.BaseBranch) ? "HEAD" : git.BaseBranch;
        var quotedPath = PosixQuote(git.WorktreePath);
        var quotedBase = PosixQuote($"{baseRef}..HEAD");

        var script =
            $"cd -- {quotedPath} || exit 97\n" +
            "branch=$(git rev-parse --abbrev-ref HEAD 2>/dev/null || echo '')\n" +
            $"ahead=$(git rev-list --count {quotedBase} 2>/dev/null || echo 0)\n" +
            "dirty=$(git status --porcelain 2>/dev/null | wc -l | tr -d ' ')\n" +
            "printf '%s\\n%s\\n%s\\n' \"$branch\" \"$ahead\" \"$dirty\"\n";

        try
        {
            var result = await sandbox.RunAsync(
                workspaceKey,
                new RunRequest(script, Stdin: null, TimeoutSeconds: 15, Checkpoint: null, CommandSeconds: 10),
                ct);

            if (result.ExitCode == 0)
            {
                var lines = (result.Stdout ?? "").Split('\n');
                if (lines.Length >= 1 && !string.IsNullOrWhiteSpace(lines[0]))
                {
                    var b = lines[0].Trim();
                    if (!string.Equals(b, "HEAD", StringComparison.Ordinal))
                        git.Branch = b;
                }
                if (lines.Length >= 2 && int.TryParse(lines[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ahead))
                    git.CommitsAhead = Math.Max(0, ahead);
                if (lines.Length >= 3 && int.TryParse(lines[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var dirty))
                    git.DirtyFiles = Math.Max(0, dirty);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogDebug(e, "Git worktree status probe failed for run {RunId}.", run.Id);
        }

        var hosts = AllowedGitHosts();
        if (hosts.Count > 0 && ExtractPrFromSteps(steps, hosts, audience, orgSnapshot) is { } pr)
        {
            git.PrUrl = pr.Url;
            git.PrNumber = pr.Number;
        }

        git.UpdatedAt = clock.GetUtcNow();
    }

    public Task CleanupIfCleanAsync(TurnContext ctx, SubagentRun run, CancellationToken ct) =>
        CleanupIfCleanAsync(Workspaces.For(ctx).Key, run, ct);

    /// <summary>
    /// Removes the worktree when it has no commits ahead and no dirty files on completion;
    /// retains dirty or ahead worktrees for inspection or merging.
    /// </summary>
    public async Task CleanupIfCleanAsync(string workspaceKey, SubagentRun run, CancellationToken ct)
    {
        if (run.Git is not { } git || string.IsNullOrWhiteSpace(git.WorktreePath))
            return;
        if (git.CommitsAhead > 0 || git.DirtyFiles > 0)
            return;

        var quotedPath = PosixQuote(git.WorktreePath);
        var quotedBranch = PosixQuote(git.Branch);
        var script =
            "root=$(git rev-parse --show-toplevel 2>/dev/null) || exit 0\n" +
            "cd \"$root\" || exit 0\n" +
            $"git worktree remove --force {quotedPath} 2>/dev/null || rm -rf {quotedPath}\n" +
            "git worktree prune 2>/dev/null || true\n" +
            $"git branch -d {quotedBranch} 2>/dev/null || true\n";

        try
        {
            await sandbox.RunAsync(
                workspaceKey,
                new RunRequest(script, Stdin: null, TimeoutSeconds: 20, Checkpoint: null, CommandSeconds: 15),
                ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogDebug(e, "Clean worktree cleanup failed for run {RunId}.", run.Id);
        }
    }

    /// <summary>
    /// Extracts the latest valid PR/MR URL from usable, non-withheld tool outputs in <paramref name="steps"/>.
    /// </summary>
    public static (string Url, int Number)? ExtractPrFromSteps(
        IReadOnlyList<SubagentStepRecord> steps,
        IReadOnlyCollection<string> allowedGitHosts,
        IReadOnlySet<PersonId>? audience = null,
        OrgSnapshot? orgSnapshot = null)
    {
        if (allowedGitHosts.Count == 0)
            return null;

        (string Url, int Number)? found = null;
        foreach (var step in steps.OrderBy(s => s.Step))
        {
            foreach (var call in step.Calls)
            {
                if (call.Withheld || call.Outcome != ToolOutcome.Succeeded || string.IsNullOrWhiteSpace(call.Content))
                    continue;
                if (audience is not null && orgSnapshot is not null
                    && !VisibilityPolicy.UsableFor(audience, RecordVisibility.From(call.Scope), orgSnapshot))
                    continue;

                foreach (Match m in HttpsUrlRegex().Matches(call.Content))
                {
                    var candidate = m.Value.TrimEnd('.', ',', ';', ':', ')', ']', '>', '"', '\'');
                    if (TryParsePrUrl(candidate, allowedGitHosts, out var normalized, out var prNumber))
                        found = (normalized, prNumber);
                }
            }
        }
        return found;
    }

    /// <summary>
    /// Strictly validates a PR/MR URL: <c>https://</c> only, no userinfo, default port, host in
    /// <paramref name="allowedGitHosts"/>, and path <c>/owner/repo/pull/N</c> or <c>/owner/.../repo/-/merge_requests/N</c>.
    /// </summary>
    public static bool TryParsePrUrl(
        string? rawUrl,
        IReadOnlyCollection<string> allowedGitHosts,
        out string normalizedUrl,
        out int prNumber)
    {
        normalizedUrl = "";
        prNumber = 0;
        if (string.IsNullOrWhiteSpace(rawUrl) || allowedGitHosts.Count == 0)
            return false;

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort)
            return false;

        if (!allowedGitHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
            return false;

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // GitHub / Gitea / Forgejo: /owner/repo/pull/123
        if (segments.Length == 4
            && string.Equals(segments[2], "pull", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(segments[3], NumberStyles.None, CultureInfo.InvariantCulture, out prNumber)
            && prNumber > 0)
        {
            normalizedUrl = $"https://{uri.Host.ToLowerInvariant()}/{segments[0]}/{segments[1]}/pull/{prNumber.ToString(CultureInfo.InvariantCulture)}";
            return true;
        }

        // GitLab: /group/.../repo/-/merge_requests/123
        if (segments.Length >= 5
            && string.Equals(segments[^3], "-", StringComparison.Ordinal)
            && string.Equals(segments[^2], "merge_requests", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(segments[^1], NumberStyles.None, CultureInfo.InvariantCulture, out prNumber)
            && prNumber > 0)
        {
            var path = string.Join('/', segments[..^1]);
            normalizedUrl = $"https://{uri.Host.ToLowerInvariant()}/{path}/{prNumber.ToString(CultureInfo.InvariantCulture)}";
            return true;
        }

        prNumber = 0;
        return false;
    }

    private IReadOnlyCollection<string> AllowedGitHosts() =>
        gitProviders is null ? [] : gitProviders.All.Select(p => p.GitHost).ToArray();

    private static string BuildEnsureScript(string worktreePath, string branch, Guid runId)
    {
        var qPath = PosixQuote(worktreePath);
        var qBranch = PosixQuote(branch);
        var qFallback = PosixQuote($"{branch}-{runId.ToString("N")[..6]}");

        return
            "root=$(git rev-parse --show-toplevel 2>/dev/null) || { echo 'NOT_A_GIT_REPO' >&2; exit 2; }\n" +
            "cd \"$root\" || exit 2\n" +
            "base=$(git symbolic-ref --quiet --short HEAD 2>/dev/null || git rev-parse --abbrev-ref HEAD 2>/dev/null || echo 'HEAD')\n" +
            "if [ \"$base\" = 'HEAD' ] || [ -z \"$base\" ]; then base=$(git rev-parse --short HEAD 2>/dev/null || echo 'HEAD'); fi\n" +
            $"wt={qPath}\n" +
            $"branch={qBranch}\n" +
            $"fallback={qFallback}\n" +
            "if [ -e \"$wt/.git\" ] && git -C \"$wt\" rev-parse --is-inside-work-tree >/dev/null 2>&1; then\n" +
            "  cur=$(git -C \"$wt\" rev-parse --abbrev-ref HEAD 2>/dev/null || echo \"$branch\")\n" +
            "  printf '%s\\n%s\\n' \"$cur\" \"$base\"\n" +
            "  exit 0\n" +
            "fi\n" +
            "mkdir -p \"$(dirname \"$wt\")\" || exit 3\n" +
            "if git show-ref --verify --quiet \"refs/heads/$branch\"; then\n" +
            "  err=$(git worktree add \"$wt\" \"$branch\" 2>&1)\n" +
            "  rc=$?\n" +
            "  if [ $rc -ne 0 ] && printf '%s' \"$err\" | grep -qi 'already checked out at'; then\n" +
            "    branch=\"$fallback\"\n" +
            "    err=$(git worktree add -b \"$branch\" \"$wt\" HEAD 2>&1)\n" +
            "    rc=$?\n" +
            "  fi\n" +
            "else\n" +
            "  err=$(git worktree add -b \"$branch\" \"$wt\" HEAD 2>&1)\n" +
            "  rc=$?\n" +
            "fi\n" +
            "if [ $rc -ne 0 ]; then printf '%s\\n' \"$err\" >&2; exit $rc; fi\n" +
            "printf '%s\\n%s\\n' \"$branch\" \"$base\"\n";
    }

    private static string PosixQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];
}
