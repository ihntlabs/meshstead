using System.Net;

namespace Meshstead.Tools;

/// <summary>
/// DNS-pinning TCP connector for admin-configured outbound HTTP clients (search, image generation, and decision
/// classifiers). Resolves DNS once per connection, validates every returned address against <see cref="AdminUrlGuard"/>
/// and <see cref="GuardFloor"/> rules (preserving explicit loopback and container host gateway aliases for local models
/// and SearXNG while refusing metadata, link-local, unspecified, multicast, reserved, and floor-subnet targets), and
/// dials only the checked <see cref="IPAddress"/> directly without re-resolving the hostname.
/// </summary>
public sealed class AdminGuardedConnector(
    IHostResolver resolver,
    GuardFloor floor,
    Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? dial = null)
{
    private readonly Func<IPEndPoint, CancellationToken, ValueTask<Stream>> _dial = dial ?? GuardedConnector.DialAsync;

    /// <summary>
    /// Creates a <see cref="SocketsHttpHandler"/> configured with redirect/cookie/credential hygiene and live
    /// <see cref="ConnectAsync"/> DNS pinning.
    /// </summary>
    public SocketsHttpHandler CreateHandler(TimeSpan connectTimeout) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        PreAuthenticate = false,
        Credentials = null,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = connectTimeout,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        MaxResponseDrainSize = 0,
        ConnectCallback = (context, ct) => ConnectAsync(
            context.DnsEndPoint.Host,
            context.DnsEndPoint.Port,
            string.Equals(context.InitialRequestMessage?.RequestUri?.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase),
            ct),
    };

    /// <summary>
    /// Resolves <paramref name="host"/> once, verifies every address against <see cref="AdminUrlGuard"/> and
    /// <see cref="GuardFloor"/> rules, and dials a checked address directly on <paramref name="port"/>.
    /// Throws <see cref="FetchRefusedException"/> naming only <paramref name="host"/> (never resolved IPs) when refused.
    /// </summary>
    public async ValueTask<Stream> ConnectAsync(string host, int port, bool isHttps, CancellationToken ct)
    {
        var name = NormaliseHost(host);
        if (string.IsNullOrEmpty(name))
            throw new FetchRefusedException("The destination host name is empty.", FetchRefusal.NoAddress);

        if (AdminUrlGuard.IsBlockedMetadataHost(name))
            throw new FetchRefusedException($"{name} is a cloud metadata address, so Meshstead won't connect to it.", FetchRefusal.Local, floor: true);

        IPAddress[] addresses = IPAddress.TryParse(name, out var literal)
            ? [literal]
            : await resolver.ResolveAsync(name, ct);

        if (addresses.Length == 0)
            throw new FetchRefusedException($"{name} has no address, so Meshstead can't connect to it.", FetchRefusal.NoAddress);

        if (AdminUrlGuard.IsExplicitLoopbackHost(name, out _))
        {
            if (addresses.Any(a => !IsAllowedLoopbackAddress(a, floor)))
                throw new FetchRefusedException($"{name} resolved outside loopback or into a blocked subnet, so Meshstead won't connect to it.", FetchRefusal.Local, floor: true);
        }
        else if (AdminUrlGuard.IsContainerHostGateway(name))
        {
            if (addresses.Any(a => IsRefusedContainerGatewayAddress(a, floor)))
                throw new FetchRefusedException($"{name} resolved to a blocked address, so Meshstead won't connect to it.", FetchRefusal.Local, floor: true);
        }
        else if (Reach.Classify(isHttps, addresses, floor) is ReachVerdict.Refused)
        {
            throw new FetchRefusedException($"{name} is not an allowed destination address, so Meshstead won't connect to it.", FetchRefusal.Local, floor: true);
        }

        Exception? last = null;
        foreach (var address in addresses)
        {
            var target = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            try
            {
                return await _dial(new IPEndPoint(target, port), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                last = ex;
            }
        }

        throw last!;
    }

    private static bool IsAllowedLoopbackAddress(IPAddress address, GuardFloor floor)
    {
        var a = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return IPAddress.IsLoopback(a) && !AdminUrlGuard.IsInFloorSubnets(a, floor);
    }

    private static bool IsRefusedContainerGatewayAddress(IPAddress address, GuardFloor floor)
    {
        var a = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (AdminUrlGuard.IsInFloorSubnets(a, floor))
            return true;
        return !IPAddress.IsLoopback(a) && GuardFloor.IsSpecial(a);
    }

    private static string NormaliseHost(string? host)
    {
        var name = (host ?? "").Trim();
        if (name.Length > 2 && name[0] == '[' && name[^1] == ']')
            name = name[1..^1];
        name = name.TrimEnd('.');
        if (name.Length > 2 && name[0] == '[' && name[^1] == ']')
            name = name[1..^1];
        return name;
    }
}
