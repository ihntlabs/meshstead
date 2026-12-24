using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace Meshstead.Apps;

/// <summary>Who can open and use a published Meshstead App.</summary>
public enum AppScopeKind
{
    Personal = 0,
    Group = 1,
    Org = 2,
}

/// <summary>Size and retention caps for self-contained Meshstead App HTML bundles.</summary>
public static class AppBundleLimits
{
    public const int MaxBundleBytes = 5 * 1024 * 1024;
    public const int MaxVersionsKept = 10;
}

/// <summary>Metadata for one published version of a <see cref="MeshsteadApp"/>.</summary>
public sealed class AppVersionRecord
{
    public int Version { get; set; }
    public string ArtifactId { get; set; } = "";
    public long BundleBytes { get; set; }
    public string BundleSha256 { get; set; } = "";
    public string? ChangeNote { get; set; }
    public Guid PublishedByPersonId { get; set; }
    public string? PublishedByAgentId { get; set; }
    public DateTimeOffset PublishedAt { get; set; }
}

/// <summary>A published single-file HTML/JS/CSS app scoped to a person, group(s), or whole org.</summary>
public sealed partial class MeshsteadApp
{
    public const int MinSlugLength = 2;
    public const int MaxSlugLength = 48;
    public const int MaxNameLength = 80;
    public const int MaxDescriptionLength = 300;
    public const string DefaultIcon = "layout-grid";

    public static readonly FrozenSet<string> AllowedIcons = new[]
    {
        "layout-grid",
        "sprout",
        "wallet",
        "calendar",
        "gauge",
        "check-square",
        "bar-chart",
        "wrench",
        "sparkles",
        "home",
        "book-open",
        "heart",
    }.ToFrozenSet(StringComparer.Ordinal);

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Icon { get; set; } = DefaultIcon;
    public AppScopeKind ScopeKind { get; set; } = AppScopeKind.Personal;
    public Guid OwnerPersonId { get; set; }
    public List<Guid> GroupIds { get; set; } = [];
    public Guid? SourceRoomId { get; set; }
    public string? SourceAgentId { get; set; }
    public string? SourceWorkspacePath { get; set; }
    public int CurrentVersion { get; set; }
    public string CurrentArtifactId { get; set; } = "";
    public long BundleBytes { get; set; }
    public string BundleSha256 { get; set; } = "";
    public List<AppVersionRecord> Versions { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,47}$", RegexOptions.CultureInvariant)]
    private static partial Regex SlugRegex();

    [GeneratedRegex("[^a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex NonSlugRunRegex();

    public static bool IsValidSlug(string? slug) =>
        !string.IsNullOrEmpty(slug) && SlugRegex().IsMatch(slug);

    public static string NormalizeSlug(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var lower = raw.Trim().ToLowerInvariant();
        var collapsed = NonSlugRunRegex().Replace(lower, "-").Trim('-');
        if (collapsed.Length > MaxSlugLength)
            collapsed = collapsed[..MaxSlugLength].TrimEnd('-');
        return collapsed;
    }

    public static string NormalizeIcon(string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon)) return DefaultIcon;
        var candidate = icon.Trim().ToLowerInvariant();
        return AllowedIcons.Contains(candidate) ? candidate : DefaultIcon;
    }

    public static void TrimVersions(List<AppVersionRecord> versions)
    {
        if (versions.Count <= AppBundleLimits.MaxVersionsKept)
            return;

        versions.Sort((a, b) => a.Version.CompareTo(b.Version));
        var removeCount = versions.Count - AppBundleLimits.MaxVersionsKept;
        versions.RemoveRange(0, removeCount);
    }
}

/// <summary>One JSON key-value entry stored in a <see cref="MeshsteadApp"/>'s shared state store.</summary>
public sealed partial class AppStateDocument
{
    public const int MaxKeyLength = 64;
    public const int MaxKeysPerApp = 200;
    public const int MaxValueBytes = 65_536;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid AppId { get; set; }
    public string Key { get; set; } = "";
    public string ValueJson { get; set; } = "null";
    public Guid UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    [GeneratedRegex("^[a-zA-Z0-9._:-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyRegex();

    public static bool IsValidKey(string? key) =>
        !string.IsNullOrEmpty(key) && KeyRegex().IsMatch(key);
}

/// <summary>Metadata for one uploaded photo or file belonging to a <see cref="MeshsteadApp"/>.</summary>
public sealed class AppFileDocument
{
    public const int MaxFileNameLength = 120;
    public const int MaxFileBytes = 5 * 1024 * 1024;
    public const int MaxFilesPerApp = 50;
    public const long MaxTotalFileBytesPerApp = 50L * 1024 * 1024;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid AppId { get; set; }
    public string ArtifactId { get; set; } = "";
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = "";
    public Guid UploadedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Returns a clean basename at most <see cref="MaxFileNameLength"/> characters long.</summary>
    public static string SanitizeFileName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "file";

        // Drop any directory prefix using either separator style.
        var lastSlash = raw.LastIndexOfAny(['/', '\\']);
        var leaf = lastSlash >= 0 ? raw[(lastSlash + 1)..] : raw;

        Span<char> buf = stackalloc char[Math.Min(leaf.Length, MaxFileNameLength * 2)];
        var len = 0;
        foreach (var ch in leaf)
        {
            if (len >= buf.Length) break;
            if (char.IsControl(ch) || ch is < ' ' or '\x7F' || ch is '\u200B' or '\u200C' or '\u200D' or '\uFEFF'
                || ch is '\u202A' or '\u202B' or '\u202C' or '\u202D' or '\u202E' or '\u2066' or '\u2067' or '\u2068' or '\u2069')
                continue;

            buf[len++] = ch is ':' or '*' or '?' or '"' or '<' or '>' or '|' or ';' ? '_' : ch;
        }

        var cleaned = new string(buf[..len]).Trim().Trim('.');
        if (cleaned.Length == 0 || cleaned is "." or "..") return "file";

        if (cleaned.Length <= MaxFileNameLength) return cleaned;

        var ext = Path.GetExtension(cleaned);
        if (ext.Length is > 0 and <= 16)
        {
            var stemBudget = MaxFileNameLength - ext.Length;
            return cleaned[..stemBudget].TrimEnd('.', ' ') + ext;
        }

        return cleaned[..MaxFileNameLength].TrimEnd('.', ' ');
    }
}
