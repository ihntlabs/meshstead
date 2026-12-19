using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;
using Marten.Schema;

namespace Meshstead.Extensions;

/// <summary>
/// Declared and inspected runtime capabilities of an <see cref="ExtensionPack"/> so admins can review
/// external hosts, sandboxed <c>stdio</c> commands, required secrets, and bundled skill scripts before installing.
/// </summary>
public sealed class ExtensionCapabilities
{
    public bool HasStdioCommands { get; set; }
    public bool HasSkillScripts { get; set; }
    public List<string> NetworkHosts { get; set; } = [];
    public List<string> RequiredSecretKeys { get; set; } = [];
    public List<string> ScriptPaths { get; set; } = [];
    public DisclosureRiskLevel RiskLevel { get; set; } = DisclosureRiskLevel.Low;
    public bool HasHiddenUnicode { get; set; }
}

/// <summary>
/// One org-scoped Portable Extension Pack (<c>MCP + SKILL.md + mcp-app</c>) installed under
/// Admin → Integrations &amp; Bots. Tracks ownership of its <see cref="McpServerSlugs"/> and library <see cref="SkillIds"/>
/// so toggling or uninstalling cascades cleanly without executing third-party code in <c>core</c>.
/// </summary>
public sealed class ExtensionPack
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    public string PackVersion { get; set; } = "1.0.0";
    public string Description { get; set; } = "";
    public string? Author { get; set; }
    public string? Homepage { get; set; }
    public string Category { get; set; } = "Extension";
    /// <summary>Origin of this pack: <c>zip</c>, <c>manifest</c>, or <c>curated</c>.</summary>
    public string SourceKind { get; set; } = "zip";
    public bool Enabled { get; set; } = true;
    public List<string> McpServerSlugs { get; set; } = [];
    public List<Guid> SkillIds { get; set; } = [];
    public List<string> SkillNames { get; set; } = [];
    public ExtensionCapabilities Capabilities { get; set; } = new();
    public DateTimeOffset InstalledAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Guid InstalledBy { get; set; }

    [Version]
    public Guid Version { get; set; }
}

/// <summary>Bounds and normalization helpers for Portable Extension Packs.</summary>
public static partial class ExtensionPackRules
{
    public const int MaxPacksPerOrg = 25;
    public const int MaxSlugLength = 40;
    public const int MaxNameLength = 100;
    public const int MaxVersionLength = 32;
    public const int MaxDescriptionLength = 500;
    public const int MaxAuthorLength = 100;
    public const int MaxCategoryLength = 40;
    public const int MaxHomepageLength = 512;
    public const int MaxZipBytes = 2_097_152;
    public const int MaxZipEntries = 128;
    public const int MaxZipUncompressedBytes = 4_194_304;
    public const int MaxManifestBytes = 65_536;
    public const int MaxMcpServersPerPack = 5;
    public const int MaxSkillsPerPack = 10;

    [GeneratedRegex(@"^[a-z][a-z0-9_-]{1,39}\z")]
    private static partial Regex ValidSlugRegex();

    public static bool TryNormalizeSlug(string? raw, [NotNullWhen(true)] out string? slug, out string? error)
    {
        slug = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Extension pack slug is required.";
            return false;
        }
        var trimmed = raw.Trim().ToLowerInvariant();
        if (!ValidSlugRegex().IsMatch(trimmed))
        {
            error = $"Extension pack slug \"{trimmed}\" must be 2–{MaxSlugLength} lowercase letters, digits, '-' or '_' starting with a letter.";
            return false;
        }
        slug = trimmed;
        return true;
    }

    /// <summary>Derives a normalized pack slug from a raw slug or display name.</summary>
    public static bool TryDeriveSlug(string? rawSlug, string? fallbackName, [NotNullWhen(true)] out string? slug, out string? error)
    {
        if (!string.IsNullOrWhiteSpace(rawSlug))
            return TryNormalizeSlug(rawSlug, out slug, out error);

        slug = null;
        error = null;
        if (string.IsNullOrWhiteSpace(fallbackName))
        {
            error = "Extension pack id or name is required.";
            return false;
        }

        var sb = new StringBuilder(fallbackName.Length);
        var prevDash = false;
        foreach (var ch in fallbackName.Trim().ToLowerInvariant())
        {
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                if (sb.Length == 0 && ch is >= '0' and <= '9')
                    sb.Append('p');
                sb.Append(ch);
                prevDash = false;
            }
            else if (sb.Length > 0 && !prevDash && ch is '-' or '_' or ' ' or '.')
            {
                sb.Append('-');
                prevDash = true;
            }
            if (sb.Length >= MaxSlugLength) break;
        }

        var candidate = sb.ToString().TrimEnd('-', '_');
        return TryNormalizeSlug(candidate, out slug, out error);
    }

    public static bool TryNormalizeHomepage(string? raw, out string? homepage, out string? error)
    {
        homepage = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;

        var trimmed = raw.Trim();
        if (trimmed.Length > MaxHomepageLength)
        {
            error = $"Homepage URL must be at most {MaxHomepageLength} characters.";
            return false;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "Homepage URL must use http:// or https://.";
            return false;
        }
        homepage = uri.ToString();
        return true;
    }
}
