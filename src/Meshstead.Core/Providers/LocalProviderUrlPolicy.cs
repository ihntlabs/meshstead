using System.Net;
using System.Net.Sockets;

namespace Meshstead.Providers;

/// <summary>One discovered local OpenAI-compatible runtime (Ollama, LM Studio, or another local server).</summary>
public sealed record DiscoveredLocalRuntime(
    string Kind,
    string SuggestedSlug,
    string BaseUrl,
    IReadOnlyList<string> Models);

/// <summary>Result of probing local LLM runtimes on loopback/configured LAN hosts.</summary>
public sealed record LocalProviderDiscoveryResponse(IReadOnlyList<DiscoveredLocalRuntime> Runtimes);

/// <summary>Probes local OpenAI-compatible runtimes (Ollama, LM Studio) without coupling Tools to Agent.</summary>
public interface ILocalProviderDiscovery
{
    Task<LocalProviderDiscoveryResponse> DiscoverAsync(string? customBaseUrl, CancellationToken ct);
}

public sealed class NoLocalProviderDiscovery : ILocalProviderDiscovery
{
    public Task<LocalProviderDiscoveryResponse> DiscoverAsync(string? customBaseUrl, CancellationToken ct) =>
        Task.FromResult(new LocalProviderDiscoveryResponse([]));
}

/// <summary>
/// Local-only URL allowlist shared by Core, Tools, Agent, and Web for keyless local LLM/capability runtimes
/// (loopback, <c>host.docker.internal</c>, <c>host.containers.internal</c>, and RFC1918 private LAN IPv4 addresses).
/// Explicitly rejects link-local/cloud metadata (<c>169.254.0.0/16</c>, <c>fe80::/10</c>), <c>0.0.0.0/8</c>, <c>::</c>,
/// embedded credentials, and public hosts.
/// </summary>
public static class LocalProviderUrlPolicy
{
    public static bool IsAllowedLocalProviderUrl(string? baseUrl) =>
        TryParseAllowedOrigin(baseUrl, out _);

    public static bool TryParseAllowedOrigin(string? baseUrl, out Uri? origin)
    {
        origin = null;
        if (string.IsNullOrWhiteSpace(baseUrl)) return false;
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;

        var host = uri.Host.TrimEnd('.');
        if (string.IsNullOrEmpty(host)) return false;
        if (host.StartsWith('[') && host.EndsWith(']'))
            host = host[1..^1];

        if (!IsAllowedLocalHost(host)) return false;

        var builder = new UriBuilder(uri.Scheme.ToLowerInvariant(), uri.Host.ToLowerInvariant(), uri.IsDefaultPort ? -1 : uri.Port);
        origin = builder.Uri;
        return true;
    }

    private static bool IsAllowedLocalHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "host.docker.internal", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "host.containers.internal", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host, out var ip))
            return false;

        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            // Reject 0.0.0.0/8 ("this network"), 169.254.0.0/16 (link-local / cloud metadata), and multicast/broadcast.
            if (b[0] == 0) return false;
            if (b[0] == 169 && b[1] == 254) return false;
            if (b[0] >= 224) return false;

            // Loopback 127.0.0.0/8
            if (b[0] == 127) return true;
            // RFC1918 private LAN: 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16
            if (b[0] == 10) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // Allow IPv6 loopback (::1) only; reject ::, link-local fe80::/10, multicast, and global unicast.
            return IPAddress.IsLoopback(ip);
        }

        return false;
    }
}
