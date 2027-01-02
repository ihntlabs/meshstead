using System.Globalization;
using System.Text.RegularExpressions;

namespace Meshstead.Providers;

/// <summary>
/// Strict validator and canonicalizer for Ollama model references.
/// Blocks custom OCI registry hostnames, traversal segments (<c>..</c>), embedded ports, and control/format characters.
/// </summary>
public static partial class OllamaModelName
{
    public const int MaxRawLength = 260;
    public const int MaxModelLength = 200;

    [GeneratedRegex(@"^(?:ollama\s+(?:pull|run))\s+(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CliPrefixPattern();

    [GeneratedRegex(@"^sha256:[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex DigestPattern();

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9._-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex SegmentPattern();

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamespacePattern();

    public static bool TryParse(string? raw, out string submitted, out string canonical, out string? error)
    {
        submitted = "";
        canonical = "";
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Enter a model name to pull or remove.";
            return false;
        }

        if (raw.Length > MaxRawLength)
        {
            error = $"Model name must be {MaxRawLength} characters or fewer.";
            return false;
        }

        var value = raw.Trim();
        var cliMatch = CliPrefixPattern().Match(value);
        if (cliMatch.Success)
            value = cliMatch.Groups[1].Value.Trim();

        if (value.Length is 0 or > MaxModelLength)
        {
            error = $"Model name must be between 1 and {MaxModelLength} characters.";
            return false;
        }

        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c)
                || char.IsControl(c)
                || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.Surrogate
                || c is '\\' or '?' or '#' or '%')
            {
                error = "Model name contains invalid characters or whitespace.";
                return false;
            }
        }

        if (value.Contains("://", StringComparison.Ordinal) || value.Contains("..", StringComparison.Ordinal))
        {
            error = "Model name cannot include URL schemes or '..'.";
            return false;
        }

        // Split optional @sha256:<hex> digest suffix.
        string? digest = null;
        var preDigest = value;
        var atIndex = value.IndexOf('@');
        if (atIndex >= 0)
        {
            if (value.IndexOf('@', atIndex + 1) >= 0)
            {
                error = "Model name cannot contain more than one '@'.";
                return false;
            }

            var rawDigest = value[(atIndex + 1)..];
            if (!DigestPattern().IsMatch(rawDigest))
            {
                error = "Model digest must be 'sha256:' followed by 64 hex characters.";
                return false;
            }

            digest = rawDigest.ToLowerInvariant();
            preDigest = value[..atIndex];
        }

        // Split optional :tag suffix; reject any colon before the last slash (blocks host:port/...).
        var lastSlash = preDigest.LastIndexOf('/');
        var firstColon = preDigest.IndexOf(':');
        if (firstColon >= 0 && firstColon < lastSlash)
        {
            error = "Custom registry hosts and ports are not allowed in model names.";
            return false;
        }

        string? tag = null;
        var pathPart = preDigest;
        if (firstColon >= 0)
        {
            if (preDigest.IndexOf(':', firstColon + 1) >= 0)
            {
                error = "Model name cannot contain more than one tag separator ':'.";
                return false;
            }

            tag = preDigest[(firstColon + 1)..];
            if (!SegmentPattern().IsMatch(tag))
            {
                error = "Model tag may only contain letters, numbers, '.', '_', and '-'.";
                return false;
            }

            pathPart = preDigest[..firstColon];
        }

        var segments = pathPart.Split('/');
        if (segments.Any(s => s.Length == 0 || s == "."))
        {
            error = "Model name contains an empty or invalid path segment.";
            return false;
        }

        string normalizedPath;
        switch (segments.Length)
        {
            case 1:
                if (!SegmentPattern().IsMatch(segments[0]))
                {
                    error = "Model name may only contain letters, numbers, '.', '_', and '-'.";
                    return false;
                }
                normalizedPath = segments[0];
                break;

            case 2:
                if (string.Equals(segments[0], "localhost", StringComparison.OrdinalIgnoreCase)
                    || !NamespacePattern().IsMatch(segments[0]))
                {
                    error = "Model namespace must be a valid Ollama library namespace.";
                    return false;
                }
                if (!SegmentPattern().IsMatch(segments[1]))
                {
                    error = "Model name may only contain letters, numbers, '.', '_', and '-'.";
                    return false;
                }
                normalizedPath = $"{segments[0]}/{segments[1]}";
                break;

            case 3:
                var registry = NormalizeRegistry(segments[0]);
                if (registry is null)
                {
                    error = "Only Ollama library models and Hugging Face (hf.co) models can be pulled.";
                    return false;
                }
                if (!SegmentPattern().IsMatch(segments[1]) || !SegmentPattern().IsMatch(segments[2]))
                {
                    error = "Repository owner and name may only contain letters, numbers, '.', '_', and '-'.";
                    return false;
                }
                normalizedPath = $"{registry}/{segments[1]}/{segments[2]}";
                break;

            default:
                error = "Model name has too many path segments.";
                return false;
        }

        var tagSuffix = tag is not null ? $":{tag}" : "";
        var digestSuffix = digest is not null ? $"@{digest}" : "";
        submitted = $"{normalizedPath}{tagSuffix}{digestSuffix}";
        canonical = tag is null && digest is null
            ? $"{normalizedPath}:latest"
            : submitted;
        return true;
    }

    public static bool Equivalent(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;

        if (TryParse(a, out _, out var canonicalA, out _)
            && TryParse(b, out _, out var canonicalB, out _))
        {
            return string.Equals(
                StripDefaultLibraryPrefix(canonicalA),
                StripDefaultLibraryPrefix(canonicalB),
                StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeRegistry(string segment)
    {
        if (string.Equals(segment, "hf.co", StringComparison.OrdinalIgnoreCase)
            || string.Equals(segment, "huggingface.co", StringComparison.OrdinalIgnoreCase))
        {
            return "hf.co";
        }

        if (string.Equals(segment, "registry.ollama.ai", StringComparison.OrdinalIgnoreCase))
            return "registry.ollama.ai";

        return null;
    }

    private static string StripDefaultLibraryPrefix(string canonical)
    {
        const string fullPrefix = "registry.ollama.ai/library/";
        const string shortPrefix = "library/";

        if (canonical.StartsWith(fullPrefix, StringComparison.OrdinalIgnoreCase))
            return canonical[fullPrefix.Length..];

        if (canonical.StartsWith(shortPrefix, StringComparison.OrdinalIgnoreCase))
            return canonical[shortPrefix.Length..];

        return canonical;
    }
}
