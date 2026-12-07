using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace Meshstead.Knowledge;

/// <summary>
/// Configuration for external Knowledge sync sources (<c>Meshstead:Knowledge</c>).
/// Enforces fail-closed directory root allowlisting and symlink escape protection.
/// </summary>
public sealed class KnowledgeSyncOptions
{
    public const string Section = "Meshstead:Knowledge";

    public List<string> AllowedSourceRoots { get; set; } = [];
    public long MaxFileBytes { get; set; } = 2 * 1024 * 1024;
    public int MaxFilesPerSync { get; set; } = 2_000;
    public int GitTimeoutSeconds { get; set; } = 120;
    public int PollIntervalSeconds { get; set; } = 60;

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Validates that <paramref name="rawPath"/> is non-empty, resolves its canonical path and any symlink targets
    /// (including ancestor directories), and verifies it stays strictly inside one of <see cref="AllowedSourceRoots"/>.
    /// Fails closed when <see cref="AllowedSourceRoots"/> is empty.
    /// </summary>
    public bool TryValidateDirectoryPath(string? rawPath, out string canonicalPath, out string? error)
    {
        canonicalPath = "";
        if (AllowedSourceRoots.Count == 0)
        {
            error = "Directory knowledge sync is disabled because Meshstead:Knowledge:AllowedSourceRoots is not configured. Ask an administrator to configure AllowedSourceRoots.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "Directory path is required.";
            return false;
        }

        var full = Path.GetFullPath(rawPath.Trim());
        var resolved = ResolveCanonicalPath(full);

        foreach (var rawRoot in AllowedSourceRoots)
        {
            if (string.IsNullOrWhiteSpace(rawRoot)) continue;
            var canonicalRoot = ResolveCanonicalPath(Path.GetFullPath(rawRoot.Trim()));
            if (IsWithinRoot(resolved, canonicalRoot))
            {
                canonicalPath = resolved;
                error = null;
                return true;
            }
        }

        error = "Directory path must be inside one of the configured Meshstead:Knowledge:AllowedSourceRoots.";
        return false;
    }

    /// <summary>
    /// Verifies that <paramref name="entryPath"/> (file or directory) and any symlink target along its path
    /// remain strictly inside <paramref name="canonicalRoot"/>.
    /// </summary>
    public static bool IsEntryInsideRoot(string entryPath, string canonicalRoot, out string resolvedPath)
    {
        var full = Path.GetFullPath(entryPath);
        resolvedPath = ResolveCanonicalPath(full);
        return IsWithinRoot(resolvedPath, canonicalRoot);
    }

    /// <summary>
    /// Validates <see cref="KnowledgeSourceConfig.WritebackSubfolder"/>: must be a relative subfolder name/path
    /// with no leading/trailing slashes or <c>..</c> segments.
    /// </summary>
    public static bool TryNormalizeWritebackSubfolder(string? raw, out string? normalized, out string? error)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            normalized = null;
            error = null;
            return true;
        }

        var trimmed = raw.Trim().Trim('/', '\\');
        if (!KnowledgeDocument.TryNormalizePath(trimmed, out var norm, out error))
        {
            normalized = null;
            return false;
        }

        normalized = norm;
        error = null;
        return true;
    }

    /// <summary>
    /// Resolves <paramref name="fullPath"/> by following <see cref="FileSystemInfo.ResolveLinkTarget(bool)"/>
    /// on existing ancestor directories and the leaf entry itself.
    /// </summary>
    public static string ResolveCanonicalPath(string fullPath)
    {
        var normalized = Path.GetFullPath(fullPath);

        // Walk from root down to the deepest existing segment so intermediate directory symlinks are resolved too.
        var root = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(root))
            return normalized;

        var remainder = normalized[root.Length..];
        var parts = remainder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = root;

        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            var isLast = i == parts.Length - 1;

            if (Directory.Exists(current))
            {
                var di = new DirectoryInfo(current);
                var target = di.ResolveLinkTarget(returnFinalTarget: true);
                if (target is not null)
                    current = Path.GetFullPath(target.FullName);
            }
            else if (isLast && File.Exists(current))
            {
                var fi = new FileInfo(current);
                var target = fi.ResolveLinkTarget(returnFinalTarget: true);
                if (target is not null)
                    current = Path.GetFullPath(target.FullName);
            }
        }

        return TrimTrailingSeparator(current);
    }

    public static bool IsWithinRoot(string candidatePath, string canonicalRoot)
    {
        var candidate = TrimTrailingSeparator(candidatePath);
        var root = TrimTrailingSeparator(canonicalRoot);
        if (string.Equals(candidate, root, PathComparison))
            return true;

        var prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, PathComparison);
    }

    private static string TrimTrailingSeparator(string path)
    {
        var root = Path.GetPathRoot(path);
        if (string.Equals(path, root, PathComparison))
            return path;
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}

/// <summary>
/// Matches relative forward-slash paths against glob patterns supporting <c>**</c>, <c>*</c>, and <c>?</c>.
/// </summary>
public static class KnowledgeGlobMatcher
{
    private static readonly ConcurrentDictionary<string, Regex> Cache = new(StringComparer.Ordinal);

    public static bool IsIgnored(string relativePath, IReadOnlyList<string>? ignoreGlobs)
    {
        if (ignoreGlobs is null || ignoreGlobs.Count == 0 || string.IsNullOrWhiteSpace(relativePath))
            return false;

        var normPath = relativePath.Replace('\\', '/').TrimStart('/');
        foreach (var glob in ignoreGlobs)
        {
            if (string.IsNullOrWhiteSpace(glob)) continue;
            if (IsMatch(normPath, glob))
                return true;
        }
        return false;
    }

    public static bool IsMatch(string relativePath, string glob)
    {
        var normPath = relativePath.Replace('\\', '/').TrimStart('/');
        var normGlob = glob.Trim().Replace('\\', '/').TrimStart('/');
        if (normGlob.Length == 0) return false;

        var regex = Cache.GetOrAdd(normGlob, CompileGlob);
        return regex.IsMatch(normPath);
    }

    private static Regex CompileGlob(string glob)
    {
        var sb = new StringBuilder("^");
        var i = 0;
        while (i < glob.Length)
        {
            var c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    if (i + 2 < glob.Length && glob[i + 2] == '/')
                    {
                        sb.Append("(?:.+/)?");
                        i += 3;
                        continue;
                    }
                    sb.Append(".*");
                    i += 2;
                    continue;
                }
                sb.Append("[^/]*");
                i++;
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
                i++;
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
                i++;
            }
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }
}
