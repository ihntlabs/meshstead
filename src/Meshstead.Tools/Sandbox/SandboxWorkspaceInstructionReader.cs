using System.Security.Cryptography;
using System.Text;
using Meshstead.Sandbox.Protocol;
using Meshstead.Turns;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools;

/// <summary>
/// Discovers workspace-root and path-scoped nested instruction files (<c>.meshstead.md</c>, <c>AGENTS.md</c>, <c>CLAUDE.md</c>)
/// through <see cref="ISandboxClient"/>, deduplicating identical contents and enforcing strict per-file and total character bounds.
/// </summary>
public sealed class SandboxWorkspaceInstructionReader(ISandboxClient sandbox, ILogger<SandboxWorkspaceInstructionReader> logger) : IWorkspaceInstructionReader
{
    public const int MaxFileChars = 8_000;
    public const int MaxTotalChars = 16_000;
    public const int MaxSubdirectories = 8;
    private static readonly TimeSpan DiscoveryBudget = TimeSpan.FromSeconds(5);

    public static readonly IReadOnlyList<string> CandidateFiles =
    [
        ".meshstead.md",
        "AGENTS.md",
        "CLAUDE.md",
    ];

    public Task<IReadOnlyList<WorkspaceInstructionFile>> ReadAsync(TurnContext ctx, CancellationToken ct) =>
        ReadAsync(ctx, touchedPaths: null, ct);

    public async Task<IReadOnlyList<WorkspaceInstructionFile>> ReadAsync(
        TurnContext ctx,
        IReadOnlyCollection<string>? touchedPaths,
        CancellationToken ct)
    {
        var workspace = Workspaces.For(ctx);
        using var wsScope = Meshstead.WorkspaceBindings.WorkspaceExecutionContext.PushTurn(ctx);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(DiscoveryBudget);

        var rootTargets = await FindCandidateFilesAsync(workspace.Key, FileRun.Root, prefix: null, budget.Token, ct);
        var subdirs = ResolveSubdirectories(touchedPaths);
        var subdirTargetLists = subdirs.Count > 0
            ? await Task.WhenAll(subdirs.Select(dir => FindCandidateFilesAsync(workspace.Key, dir, prefix: dir, budget.Token, ct)))
            : [];

        var allTargets = new List<string>(rootTargets.Count + subdirTargetLists.Sum(l => l.Count));
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in rootTargets.Concat(subdirTargetLists.SelectMany(l => l)))
        {
            if (seenPaths.Add(path))
                allTargets.Add(path);
        }

        if (allTargets.Count == 0) return [];

        var reads = await Task.WhenAll(allTargets.Select(file => TryReadOneAsync(workspace.Key, file, budget.Token)));

        var seenHashes = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<WorkspaceInstructionFile>();
        var remainingTotal = MaxTotalChars;

        foreach (var item in reads)
        {
            if (item is null || remainingTotal <= 0) continue;
            var (name, rawText) = item.Value;
            if (string.IsNullOrWhiteSpace(rawText)) continue;

            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawText)));
            if (!seenHashes.Add(hash)) continue;

            var limit = Math.Min(MaxFileChars, remainingTotal);
            var truncated = rawText.Length > limit;
            var content = truncated ? rawText[..TextCuts.End(rawText, limit)] : rawText;
            remainingTotal -= content.Length;
            result.Add(new WorkspaceInstructionFile(name, content, truncated));
        }

        return result;
    }

    /// <summary>
    /// Expands <paramref name="touchedPaths"/> into deduplicated, traversal-safe ancestor subdirectories
    /// ordered shallowest-to-deepest (capped at <see cref="MaxSubdirectories"/>).
    /// </summary>
    public static IReadOnlyList<string> ResolveSubdirectories(IReadOnlyCollection<string>? touchedPaths)
    {
        if (touchedPaths is null || touchedPaths.Count == 0) return [];

        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var raw in touchedPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var p = raw.Trim().Replace('\\', '/');
            if (p.Contains('\0')) continue;
            if (p.StartsWith("/workspace/", StringComparison.Ordinal)) p = p["/workspace/".Length..];
            else if (p == "/workspace" || p.StartsWith('/')) continue;

            while (p.StartsWith("./", StringComparison.Ordinal)) p = p[2..];
            p = p.Trim('/');
            if (p.Length == 0 || p == ".") continue;

            var segments = p.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Any(s => s is "." or "..")) continue;

            // Walk every prefix from shallowest to deepest so parent instructions precede nested ones.
            var prefix = new StringBuilder();
            for (var i = 0; i < segments.Length; i++)
            {
                if (i > 0) prefix.Append('/');
                prefix.Append(segments[i]);
                var candidate = prefix.ToString();
                if (seen.Add(candidate))
                {
                    dirs.Add(candidate);
                    if (dirs.Count >= MaxSubdirectories)
                        return dirs;
                }
            }
        }

        return dirs;
    }

    private async Task<IReadOnlyList<string>> FindCandidateFilesAsync(
        string workspaceKey,
        string directory,
        string? prefix,
        CancellationToken budgetCt,
        CancellationToken callerCt)
    {
        FileListing? listing;
        try
        {
            listing = await sandbox.ListAsync(workspaceKey, directory, budgetCt);
        }
        catch (OperationCanceledException) when (!callerCt.IsCancellationRequested)
        {
            return [];
        }
        catch (SandboxUnavailableException)
        {
            return [];
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogDebug(e, "Workspace instruction discovery failed while listing {Directory} in {Workspace}", directory, workspaceKey);
            return [];
        }

        if (listing is null) return [];

        var present = listing.Entries
            .Where(e => e.Kind is "file" or "link")
            .Select(e => e.Name)
            .ToHashSet(StringComparer.Ordinal);

        var targets = new List<string>(CandidateFiles.Count);
        foreach (var candidate in CandidateFiles)
        {
            if (present.Contains(candidate))
                targets.Add(prefix is null ? candidate : $"{prefix}/{candidate}");
        }
        return targets;
    }

    private async Task<(string Name, string Content)?> TryReadOneAsync(string workspaceKey, string fileName, CancellationToken ct)
    {
        try
        {
            var file = await sandbox.ReadFileAsync(workspaceKey, fileName, ct);
            if (file is null || file.Binary || string.IsNullOrWhiteSpace(file.Text))
                return null;
            return (fileName, file.Text);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (SandboxUnavailableException)
        {
            return null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogDebug(e, "Could not read workspace instruction file {File} in {Workspace}", fileName, workspaceKey);
            return null;
        }
    }
}
