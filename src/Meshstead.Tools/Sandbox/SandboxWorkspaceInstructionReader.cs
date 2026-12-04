using System.Security.Cryptography;
using System.Text;
using Meshstead.Sandbox.Protocol;
using Meshstead.Turns;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools;

/// <summary>
/// Discovers workspace-root instruction files (<c>.meshstead.md</c>, <c>AGENTS.md</c>, <c>CLAUDE.md</c>)
/// through <see cref="ISandboxClient"/>, deduplicating identical contents and enforcing strict per-file and total character bounds.
/// </summary>
public sealed class SandboxWorkspaceInstructionReader(ISandboxClient sandbox, ILogger<SandboxWorkspaceInstructionReader> logger) : IWorkspaceInstructionReader
{
    public const int MaxFileChars = 8_000;
    public const int MaxTotalChars = 16_000;
    private static readonly TimeSpan DiscoveryBudget = TimeSpan.FromSeconds(5);

    public static readonly IReadOnlyList<string> CandidateFiles =
    [
        ".meshstead.md",
        "AGENTS.md",
        "CLAUDE.md",
    ];

    public async Task<IReadOnlyList<WorkspaceInstructionFile>> ReadAsync(TurnContext ctx, CancellationToken ct)
    {
        var workspace = Workspaces.For(ctx);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(DiscoveryBudget);

        FileListing? listing;
        try
        {
            listing = await sandbox.ListAsync(workspace.Key, FileRun.Root, budget.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return [];
        }
        catch (SandboxUnavailableException)
        {
            return [];
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogDebug(e, "Workspace instruction discovery failed while listing {Workspace}", workspace.Key);
            return [];
        }

        if (listing is null) return [];

        var present = listing.Entries
            .Where(e => e.Kind is "file" or "link")
            .Select(e => e.Name)
            .ToHashSet(StringComparer.Ordinal);

        var targets = CandidateFiles.Where(present.Contains).ToList();
        if (targets.Count == 0) return [];

        var reads = await Task.WhenAll(targets.Select(file => TryReadOneAsync(workspace.Key, file, budget.Token)));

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
