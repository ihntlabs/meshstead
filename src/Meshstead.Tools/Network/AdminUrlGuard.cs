using System.Collections.Frozen;
using System.Net;
using System.Net.Sockets;
using Meshstead.Providers;

namespace Meshstead.Tools;

/// <summary>
/// Enforces the SSRF floor across custom provider, search, voice, image generation, and inline admin config URLs.
/// Every custom URL must be either a canonical hosted preset, an explicitly allowed local provider URL
/// (<see cref="LocalProviderUrlPolicy.IsAllowedLocalProviderUrl"/>), or pass <see cref="Reach.Classify"/> against
/// <see cref="GuardFloor"/> (never <see cref="ReachVerdict.Refused"/>).
/// </summary>
public static class AdminUrlGuard
{
    private static readonly FrozenSet<string> BlockedMetadataHosts =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "metadata.google.internal",
            "metadata.goog",
            "metadata.azure.com",
            "instance-data",
            "metadata",
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static async Task<(Uri? Uri, string? Error)> ValidateCustomUrlAsync(
        string? rawUrl,
        IHostResolver resolver,
        GuardFloor floor,
        bool allowQuery,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return (null, "Enter an absolute http or https URL.");

        var trimmed = rawUrl.Trim();
        if (trimmed.Contains('@', StringComparison.Ordinal) || trimmed.Contains('#', StringComparison.Ordinal))
            return (null, "URL must not contain credentials or a fragment.");
        if (!allowQuery && trimmed.Contains('?', StringComparison.Ordinal))
            return (null, "URL must not contain a query string.");

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return (null, "Enter a valid absolute http or https URL.");
        }

        var host = uri.Host.TrimEnd('.');
        if (host.StartsWith('[') && host.EndsWith(']'))
            host = host[1..^1];

        if (IsBlockedMetadataHost(host))
            return (null, $"Meshstead can't reach {host}:{uri.Port}: cloud metadata addresses are not allowed.");

        // 1. Canonical hosted preset URLs (pinned HTTPS origins).
        if (ProviderPresets.IsCanonicalUrl(trimmed))
            return (uri, null);

        // 2. Explicitly allowed local provider URLs (loopback, host.docker.internal, RFC1918 LAN IPv4).
        if (LocalProviderUrlPolicy.IsAllowedLocalProviderUrl(trimmed))
            return (uri, null);

        // 3. All other IP literals and hostnames must pass Reach.Classify(..., GuardFloor).
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await resolver.ResolveAsync(host, ct);
            }
            catch (SocketException)
            {
                addresses = [];
            }
        }

        var isHttps = uri.Scheme == Uri.UriSchemeHttps;
        return Reach.Classify(isHttps, addresses, floor) switch
        {
            ReachVerdict.Public or ReachVerdict.Internal => (uri, null),
            ReachVerdict.Refused refused => (null, Reach.Says(refused.Why, host, uri.Port)),
            _ => (null, $"Meshstead can't reach {host}:{uri.Port}."),
        };
    }

    private static bool IsBlockedMetadataHost(string host) =>
        BlockedMetadataHosts.Contains(host)
        || host.EndsWith(".metadata.google.internal", StringComparison.OrdinalIgnoreCase);
}
