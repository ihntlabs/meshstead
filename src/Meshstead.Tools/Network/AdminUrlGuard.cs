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

        // 2. Explicit loopback or container-host-gateway aliases for local runtimes
        //    (exempt from GuardFloor's loopback refusal, while still enforcing GuardFloor.Subnets).
        //    Ordinary RFC1918 LAN IPs (10/8, 172.16/12, 192.168/16) intentionally fall through to
        //    Reach.Classify(..., floor) below so GuardFloor.Subnets and GuardFloor.HostAddresses are enforced.
        if (IsExplicitLoopbackHost(host, out var loopbackIp))
        {
            if (loopbackIp is not null && IsInFloorSubnets(loopbackIp, floor))
                return (null, Reach.Says(ReachRefusal.Floor, host, uri.Port));
            return (uri, null);
        }

        if (IsContainerHostGateway(host))
        {
            var resolvedGateway = await TryResolveAsync(resolver, host, ct);
            foreach (var addr in resolvedGateway)
            {
                if (IsInFloorSubnets(addr, floor))
                    return (null, Reach.Says(ReachRefusal.Floor, host, uri.Port));
            }
            return (uri, null);
        }

        // 3. All other IP literals (including RFC1918 LAN IPs) and hostnames must pass Reach.Classify(..., GuardFloor).
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            addresses = await TryResolveAsync(resolver, host, ct);
        }

        var isHttps = uri.Scheme == Uri.UriSchemeHttps;
        return Reach.Classify(isHttps, addresses, floor) switch
        {
            ReachVerdict.Public or ReachVerdict.Internal => (uri, null),
            ReachVerdict.Refused refused => (null, Reach.Says(refused.Why, host, uri.Port)),
            _ => (null, $"Meshstead can't reach {host}:{uri.Port}."),
        };
    }

    private static async Task<IPAddress[]> TryResolveAsync(IHostResolver resolver, string host, CancellationToken ct)
    {
        try
        {
            return await resolver.ResolveAsync(host, ct);
        }
        catch (SocketException)
        {
            return [];
        }
    }

    internal static bool IsExplicitLoopbackHost(string host, out IPAddress? literal)
    {
        literal = null;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!IPAddress.TryParse(host, out var parsed))
            return false;

        if (parsed.IsIPv4MappedToIPv6)
            parsed = parsed.MapToIPv4();

        if (!IPAddress.IsLoopback(parsed))
            return false;

        literal = parsed;
        return true;
    }

    internal static bool IsContainerHostGateway(string host) =>
        string.Equals(host, "host.docker.internal", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "host.containers.internal", StringComparison.OrdinalIgnoreCase);

    internal static bool IsInFloorSubnets(IPAddress address, GuardFloor floor)
    {
        var a = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        foreach (var (network, prefix) in floor.Subnets)
        {
            if (InSubnet(a, network, prefix))
                return true;
        }
        return false;
    }

    private static bool InSubnet(IPAddress a, IPAddress network, int prefix)
    {
        if (a.AddressFamily != network.AddressFamily) return false;
        var x = a.GetAddressBytes();
        var n = network.GetAddressBytes();
        var whole = Math.Min(prefix, x.Length * 8) / 8;
        if (!x.AsSpan(0, whole).SequenceEqual(n.AsSpan(0, whole))) return false;
        var rest = prefix - whole * 8;
        if (rest <= 0 || whole >= x.Length) return true;
        var mask = (byte)(0xFF << (8 - rest));
        return (x[whole] & mask) == (n[whole] & mask);
    }

    internal static bool IsBlockedMetadataHost(string host) =>
        BlockedMetadataHosts.Contains(host)
        || host.EndsWith(".metadata.google.internal", StringComparison.OrdinalIgnoreCase);
}
