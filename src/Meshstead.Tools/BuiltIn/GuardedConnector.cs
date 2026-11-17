using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Meshstead.Tools;

/// <summary>Looks up the addresses of a host name. In production this is DNS.</summary>
public interface IHostResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct);
}

/// <summary>Looks names up with the system's DNS resolver.</summary>
public sealed class DnsHostResolver : IHostResolver
{
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Dns.GetHostAddressesAsync(host, ct);
}

/// <summary>
/// The guard would not connect to a host. The message names the host as it was asked for, never an address it
/// resolved to, so a refusal does not tell anyone what is on the network.
/// </summary>
public sealed class FetchRefusedException(string message, bool unreachable = false) : Exception(message)
{
    /// <summary>True when the host could not be reached (a name with no address), not because the guard turned it away.</summary>
    public bool Unreachable { get; } = unreachable;
}

/// <summary>
/// Opens the connections <c>web_fetch</c> makes, and only to public addresses. It looks the host up once, refuses
/// unless every address it got is public (or an admin allowed the host), and then dials an address it just checked,
/// never the name. Because nothing is looked up between the check and the connection, a name whose answer changes
/// (DNS rebinding) cannot slip a private address in. A host that is already an address is checked the same way,
/// without a lookup.
/// </summary>
/// <param name="resolver">How names are looked up.</param>
/// <param name="allowHosts">
/// Hosts an admin chose to allow on the LAN. Entries and incoming hosts are normalised alike (see
/// <see cref="NormaliseHost"/>) and then must match exactly: no wildcards, and no subdomains.
/// </param>
/// <param name="dial">Opens a connection to one checked address; <see cref="DialAsync"/> in production.</param>
public sealed class GuardedConnector(IHostResolver resolver, IReadOnlySet<string> allowHosts, Func<IPEndPoint, CancellationToken, ValueTask<Stream>> dial)
{
    private readonly FrozenSet<string> _allowHosts = allowHosts
        .Select(NormaliseHost).OfType<string>().ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// A host as the connector compares it: trimmed, without a trailing dot, in ASCII (a Unicode name in its punycode
    /// form, as the HTTP handler sends it) and lower case; an IP address in its standard form. Null for something
    /// that is not a host name at all.
    /// </summary>
    public static string? NormaliseHost(string? host)
    {
        var h = host?.Trim().TrimEnd('.');
        if (string.IsNullOrEmpty(h)) return null;
        if (h.Length > 2 && h[0] == '[' && h[^1] == ']') h = h[1..^1];
        if (IPAddress.TryParse(h, out var address)) return address.ToString();
        try
        {
            return new IdnMapping().GetAscii(h).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// A connection to <paramref name="host"/> on <paramref name="port"/>. Throws <see cref="FetchRefusedException"/>
    /// when the host is not allowed; lookup and connection failures are thrown as they are.
    /// </summary>
    public async ValueTask<Stream> ConnectAsync(string host, int port, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        var name = host.Length > 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;

        IPAddress[] addresses = IPAddress.TryParse(name, out var literal)
            ? [literal]
            : await resolver.ResolveAsync(name, ct);

        if (addresses.Length == 0)
            throw new FetchRefusedException($"{host} has no address, so web_fetch can't connect to it.", unreachable: true);
        var allowed = NormaliseHost(name) is { } normal && _allowHosts.Contains(normal);
        if (!allowed && !addresses.All(UrlGuard.IsPublic))
            throw new FetchRefusedException($"{host} is on the local network or is a special address, so web_fetch won't connect to it.");

        // Every address here was checked above. Try them in order, as a browser would.
        Exception? last = null;
        foreach (var address in addresses)
        {
            var target = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            try
            {
                return await dial(new IPEndPoint(target, port), ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                last = e;
            }
        }
        throw last!;
    }

    /// <summary>Opens a TCP connection to exactly <paramref name="endpoint"/>.</summary>
    public static async ValueTask<Stream> DialAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
