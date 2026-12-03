using System.Diagnostics.CodeAnalysis;

namespace Meshstead.Orgs;

/// <summary>The three-tier workspace egress mode configured for an organization.</summary>
public enum WorkspaceNetworkMode
{
    Full = 0,
    Allowlist = 1,
    Off = 2,
}

/// <summary>A curated workspace egress preset an admin can toggle when <see cref="WorkspaceNetworkMode.Allowlist"/> is active.</summary>
public sealed record WorkspaceNetworkPreset(
    string Id,
    string Name,
    string Description,
    IReadOnlyList<string> Patterns);

/// <summary>
/// Curated egress presets, hostname/wildcard pattern validation, and host matching for org workspace allow-lists. Stored defaults on
/// <see cref="Organization"/> keep existing installs in <see cref="WorkspaceNetworkMode.Full"/> unless restricted or turned off.
/// </summary>
public static class WorkspaceNetworkAllowlist
{
    public const int MaxAllowedHosts = 200;
    public const int MaxPatternLength = 253;

    public static IReadOnlyList<WorkspaceNetworkPreset> CuratedPresets { get; } =
    [
        new(
            Id: "packages",
            Name: "Package registries",
            Description: "npm, PyPI, NuGet, Rust crates, Go modules, RubyGems, Maven, and distro repos",
            Patterns:
            [
                "registry.npmjs.org",
                "*.npmjs.org",
                "registry.yarnpkg.com",
                "pypi.org",
                "files.pythonhosted.org",
                "api.nuget.org",
                "*.nuget.org",
                "crates.io",
                "static.crates.io",
                "index.crates.io",
                "proxy.golang.org",
                "sum.golang.org",
                "rubygems.org",
                "repo.maven.apache.org",
                "repo1.maven.org",
                "dl-cdn.alpinelinux.org",
                "deb.debian.org",
                "security.debian.org",
                "archive.ubuntu.com",
                "security.ubuntu.com",
            ]),
        new(
            Id: "github",
            Name: "GitHub",
            Description: "GitHub repositories, raw files, releases, and GitHub API",
            Patterns:
            [
                "github.com",
                "api.github.com",
                "raw.githubusercontent.com",
                "objects.githubusercontent.com",
                "codeload.github.com",
                "release-assets.githubusercontent.com",
            ]),
        new(
            Id: "containers",
            Name: "Container registries",
            Description: "Docker Hub, GitHub Container Registry, Quay, Microsoft Artifact Registry, and Google Container Registry",
            Patterns:
            [
                "registry-1.docker.io",
                "auth.docker.io",
                "production.cloudflare.docker.com",
                "ghcr.io",
                "*.pkg.dev",
                "quay.io",
                "mcr.microsoft.com",
                "gcr.io",
                "registry.k8s.io",
            ]),
    ];

    private static readonly IReadOnlyDictionary<string, WorkspaceNetworkPreset> PresetsById =
        CuratedPresets.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

    /// <summary>Parses a wire mode string (<c>full</c>, <c>allowlist</c>, <c>off</c>).</summary>
    public static bool TryParseMode(string? raw, out WorkspaceNetworkMode mode)
    {
        if (string.Equals(raw, "full", StringComparison.OrdinalIgnoreCase))
        {
            mode = WorkspaceNetworkMode.Full;
            return true;
        }
        if (string.Equals(raw, "allowlist", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw, "allow-list", StringComparison.OrdinalIgnoreCase))
        {
            mode = WorkspaceNetworkMode.Allowlist;
            return true;
        }
        if (string.Equals(raw, "off", StringComparison.OrdinalIgnoreCase))
        {
            mode = WorkspaceNetworkMode.Off;
            return true;
        }
        mode = default;
        return false;
    }

    public static string ToWireMode(WorkspaceNetworkMode mode) => mode switch
    {
        WorkspaceNetworkMode.Full => "full",
        WorkspaceNetworkMode.Allowlist => "allowlist",
        WorkspaceNetworkMode.Off => "off",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };

    /// <summary>
    /// Validates and canonicalizes a single domain pattern (exact host or single leading wildcard <c>*.domain.tld</c>). Rejects
    /// schemes, paths, ports, credentials, bare TLDs (<c>*.com</c>), IPv4 literals, and invalid DNS labels.
    /// </summary>
    public static bool TryNormalizePattern(string? raw, [NotNullWhen(true)] out string? normalized, out string? error)
    {
        normalized = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Allow-list entries cannot be empty.";
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Contains("://", StringComparison.Ordinal)
            || trimmed.Contains('/', StringComparison.Ordinal)
            || trimmed.Contains('\\', StringComparison.Ordinal)
            || trimmed.Contains(':', StringComparison.Ordinal)
            || trimmed.Contains('@', StringComparison.Ordinal)
            || trimmed.Contains('?', StringComparison.Ordinal)
            || trimmed.Contains('#', StringComparison.Ordinal))
        {
            error = $"\"{trimmed}\" must be a domain or *.domain pattern without a scheme, path, port, or credentials.";
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                error = $"\"{trimmed}\" contains spaces or control characters.";
                return false;
            }
        }

        var wildcard = trimmed.StartsWith("*.", StringComparison.Ordinal);
        var hostPart = wildcard ? trimmed[2..] : trimmed;
        if (trimmed.Contains('*', StringComparison.Ordinal) && (!wildcard || hostPart.Contains('*', StringComparison.Ordinal)))
        {
            error = $"\"{trimmed}\" can only use a single leading wildcard (*.example.com).";
            return false;
        }

        if (hostPart.EndsWith('.')) hostPart = hostPart[..^1];
        if (hostPart.Length == 0 || hostPart.Length > MaxPatternLength || hostPart.StartsWith('.'))
        {
            error = $"\"{trimmed}\" is not a valid hostname or wildcard pattern.";
            return false;
        }

        var labels = hostPart.Split('.');
        if (labels.Length < 2)
        {
            error = wildcard
                ? $"\"{trimmed}\" is too broad; include at least two domain labels after *."
                : $"\"{trimmed}\" must include a domain and TLD (for example, api.github.com).";
            return false;
        }

        foreach (var label in labels)
        {
            if (!IsValidDnsLabel(label))
            {
                error = $"\"{trimmed}\" contains an invalid hostname label.";
                return false;
            }
        }

        // Reject dotted IPv4 literals (last DNS label is never all digits).
        if (labels[^1].All(char.IsAsciiDigit))
        {
            error = $"\"{trimmed}\" must be a domain name, not an IP address.";
            return false;
        }

        var canonicalHost = hostPart.ToLowerInvariant();
        normalized = wildcard ? $"*.{canonicalHost}" : canonicalHost;
        return true;
    }

    public static bool TryNormalizePresets(
        IEnumerable<string>? raw,
        [NotNullWhen(true)] out IReadOnlyList<string>? normalized,
        out string? error)
    {
        normalized = null;
        error = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        if (raw is not null)
        {
            foreach (var item in raw)
            {
                var id = item?.Trim() ?? "";
                if (!PresetsById.TryGetValue(id, out var preset))
                {
                    error = $"Unknown network allow-list preset \"{id}\".";
                    return false;
                }
                if (seen.Add(preset.Id)) list.Add(preset.Id);
            }
        }
        normalized = list;
        return true;
    }

    public static bool TryNormalizeHosts(
        IEnumerable<string>? raw,
        [NotNullWhen(true)] out IReadOnlyList<string>? normalized,
        out string? error)
    {
        normalized = null;
        error = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        if (raw is not null)
        {
            foreach (var item in raw)
            {
                if (string.IsNullOrWhiteSpace(item)) continue;
                if (!TryNormalizePattern(item, out var pattern, out error)) return false;
                if (!seen.Add(pattern)) continue;
                if (list.Count >= MaxAllowedHosts)
                {
                    error = $"An allow-list can contain at most {MaxAllowedHosts} custom domain entries.";
                    return false;
                }
                list.Add(pattern);
            }
        }
        normalized = list;
        return true;
    }

    /// <summary>Expands enabled preset IDs and custom host patterns into a canonical normalized pattern set.</summary>
    public static IReadOnlySet<string> EffectivePatterns(
        IEnumerable<string>? presets,
        IEnumerable<string>? customHosts)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (presets is not null)
        {
            foreach (var id in presets)
            {
                if (PresetsById.TryGetValue(id, out var preset))
                {
                    foreach (var p in preset.Patterns) set.Add(p);
                }
            }
        }
        if (customHosts is not null)
        {
            foreach (var host in customHosts)
            {
                if (TryNormalizePattern(host, out var normalized, out _)) set.Add(normalized);
            }
        }
        return set;
    }

    /// <summary>
    /// Returns true if <paramref name="host"/> matches an exact or <c>*.domain.tld</c> pattern in <paramref name="patterns"/>. Note:
    /// <c>*.example.com</c> matches <c>a.example.com</c> and <c>a.b.example.com</c>, not the apex <c>example.com</c>.
    /// </summary>
    public static bool Allows(string? host, IReadOnlySet<string> patterns)
    {
        if (string.IsNullOrWhiteSpace(host) || patterns.Count == 0) return false;
        var canonical = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (canonical.Length == 0) return false;
        if (patterns.Contains(canonical)) return true;

        var dot = canonical.IndexOf('.');
        while (dot >= 0 && dot + 1 < canonical.Length)
        {
            var suffix = canonical[(dot + 1)..];
            if (suffix.Contains('.', StringComparison.Ordinal) && patterns.Contains($"*.{suffix}")) return true;
            dot = canonical.IndexOf('.', dot + 1);
        }
        return false;
    }

    private static bool IsValidDnsLabel(string label)
    {
        if (label.Length is 0 or > 63) return false;
        if (label[0] == '-' || label[^1] == '-') return false;
        foreach (var ch in label)
        {
            var ok = ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-';
            if (!ok) return false;
        }
        return true;
    }
}
