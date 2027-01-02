using System.Collections.Frozen;

namespace Meshstead.Providers;

/// <summary>
/// Derives the root Ollama API base URI from an <c>openai-compatible</c> provider base URL while rejecting
/// hosted provider presets, credentials, queries, and fragments and preserving reverse-proxy path prefixes.
/// </summary>
public static class OllamaEndpointUrl
{
    private const string OpenAiCompatibleKind = "openai-compatible";

    private static readonly FrozenSet<string> HostedHosts =
        ProviderPresets.HostedPresets
            .Select(p => Uri.TryCreate(p.BaseUrl, UriKind.Absolute, out var u) ? u.Host.TrimEnd('.').ToLowerInvariant() : null)
            .Where(h => !string.IsNullOrEmpty(h))
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase)!;

    public static bool TryResolve(string? providerKind, string? baseUrl, out Uri? ollamaBaseUri, out string? error)
    {
        ollamaBaseUri = null;
        error = null;

        if (!string.Equals(providerKind, OpenAiCompatibleKind, StringComparison.OrdinalIgnoreCase))
        {
            error = "Only OpenAI-compatible providers can manage Ollama models.";
            return false;
        }

        var trimmed = baseUrl?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            error = "This provider has no base URL configured.";
            return false;
        }

        if (trimmed.Contains('@') || trimmed.Contains('#'))
        {
            error = "The provider base URL cannot contain credentials or fragments.";
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            error = "The provider base URL must be an absolute http:// or https:// address.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            error = "The provider base URL must include a host name.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "The provider base URL cannot contain credentials.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.Query) || trimmed.Contains('?'))
        {
            error = "The provider base URL cannot contain a query string.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.Fragment))
        {
            error = "The provider base URL cannot contain a fragment.";
            return false;
        }

        var normalizedHost = uri.Host.TrimEnd('.');
        if (ProviderPresets.IsCanonicalUrl(trimmed) || HostedHosts.Contains(normalizedHost))
        {
            error = "Hosted API providers do not support local Ollama model management.";
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            path = path[..^3].TrimEnd('/');
        else if (path.EndsWith("/api", StringComparison.OrdinalIgnoreCase))
            path = path[..^4].TrimEnd('/');

        var builder = new UriBuilder(
            uri.Scheme.ToLowerInvariant(),
            uri.Host.ToLowerInvariant(),
            uri.IsDefaultPort ? -1 : uri.Port,
            path);

        ollamaBaseUri = builder.Uri;
        return true;
    }

    /// <summary>
    /// Joins <paramref name="relativeApiPath"/> onto <paramref name="ollamaBaseUri"/> without discarding
    /// reverse-proxy path prefixes such as <c>/ollama</c>.
    /// </summary>
    public static Uri BuildApiUri(Uri ollamaBaseUri, string relativeApiPath)
    {
        ArgumentNullException.ThrowIfNull(ollamaBaseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeApiPath);

        var root = ollamaBaseUri.ToString().TrimEnd('/');
        var relative = relativeApiPath.TrimStart('/');
        return new Uri($"{root}/{relative}", UriKind.Absolute);
    }
}
