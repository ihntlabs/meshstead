using System.Security.Cryptography;
using System.Text;

namespace Meshstead.NodeProtocol;

/// <summary>
/// Deterministic, path-leak-free helpers for isolated <c>node_clone</c> (<c>WsTargetMode.Clone</c>)
/// workspaces stored under <c>~/.local/share/meshstead-node/clones/&lt;slug&gt;</c>.
/// Shared between server and <c>meshstead-node</c> so neither side leaks raw host filesystem paths over the wire.
/// </summary>
public static class NodeClonePaths
{
    public const string DisplayClonesRoot = "~/.local/share/meshstead-node/clones";

    /// <summary>Computes the absolute host directory holding all isolated git clones under <paramref name="homeDir"/>.</summary>
    public static string ResolveClonesRootPath(string homeDir) =>
        Path.Combine(homeDir, ".local", "share", "meshstead-node", "clones");

    /// <summary>Computes a deterministic, traversal-safe directory slug for <c>(rootAlias, workspaceKey)</c>.</summary>
    public static string BuildCloneSlug(string rootAlias, string workspaceKey)
    {
        var aliasPart = SanitizeSegment(rootAlias, maxLength: 24, fallback: "root");
        var keyPart = SanitizeSegment(workspaceKey, maxLength: 32, fallback: "ws");
        var hashInput = $"{(rootAlias ?? "").Trim().ToLowerInvariant()}\n{(workspaceKey ?? "").Trim()}";
        var hash = ShortHashHex(hashInput);
        return $"{aliasPart}-{keyPart}-{hash}";
    }

    /// <summary>Computes a deterministic, git-safe branch name for a clone or worktree workspace.</summary>
    public static string BuildBranchName(string? worktreeBranch, string workspaceKey)
    {
        if (!string.IsNullOrWhiteSpace(worktreeBranch))
        {
            var cleaned = worktreeBranch.Trim();
            var sb = new StringBuilder(cleaned.Length);
            foreach (var ch in cleaned)
            {
                if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_' or '/' or '.')
                    sb.Append(ch);
            }
            var candidate = sb.ToString().Trim('/', '.', '-');
            while (candidate.Contains("..", StringComparison.Ordinal))
                candidate = candidate.Replace("..", ".", StringComparison.Ordinal);
            if (candidate.Length > 0 && candidate.Length <= 80 && !candidate.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                return candidate;
        }

        return "meshstead/ws-" + ShortHashHex(workspaceKey ?? "");
    }

    /// <summary>Returns the privacy-preserving display path (<c>~/.local/share/meshstead-node/clones/&lt;slug&gt;</c>).</summary>
    public static string BuildRelativeDisplayPath(string slug)
    {
        var safeSlug = SanitizeSlugToken(slug);
        return $"{DisplayClonesRoot}/{safeSlug}";
    }

    /// <summary>Returns the copyable command for pulling agent commits back into the user's real repository.</summary>
    public static string BuildFetchCommand(string slug, string branch)
    {
        var displayPath = BuildRelativeDisplayPath(slug);
        var safeBranch = BuildBranchName(branch, "");
        return $"git fetch {displayPath} {safeBranch}";
    }

    private static string SanitizeSegment(string? raw, int maxLength, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var sb = new StringBuilder(Math.Min(raw.Length, maxLength));
        foreach (var ch in raw.Trim())
        {
            if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_')
                sb.Append(char.ToLowerInvariant(ch));
            else
                sb.Append('_');
        }

        var stem = sb.ToString().Trim('_', '-');
        if (stem.Length > maxLength)
            stem = stem[..maxLength].TrimEnd('_', '-');
        return stem.Length == 0 ? fallback : stem;
    }

    private static string SanitizeSlugToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "clone";

        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_')
                sb.Append(char.ToLowerInvariant(ch));
        }

        var result = sb.ToString().Trim('_', '-');
        return result.Length == 0 ? "clone" : result;
    }

    private static string ShortHashHex(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(hash.AsSpan(0, 4));
    }
}
