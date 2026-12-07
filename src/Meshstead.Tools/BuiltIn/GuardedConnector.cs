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
public sealed class FetchRefusedException(string message, FetchRefusal reason, bool floor = false) : Exception(message)
{
    /// <summary>Why: a caller with words of its own (the egress gate) maps this, not the message.</summary>
    public FetchRefusal Reason { get; } = reason;

    /// <summary>
    /// Whether the floor refused it (<see cref="GuardFloor"/>): an address no listing, allowed host or reconnect ever reaches. Always
    /// with <see cref="FetchRefusal.Local"/>.
    /// </summary>
    public bool Floor { get; } = floor;
}

/// <summary>
/// Why the guard would not connect. <see cref="Local"/>: an address on the local network, or a special one (the floor,
/// or not public for a host no admin allowed). <see cref="NoAddress"/>: the name has no address at all, so the host
/// could not be reached rather than being turned away. <see cref="IPv6"/>: an IPv4-only connector had no IPv4 address
/// to dial.
/// </summary>
public enum FetchRefusal { Local, NoAddress, IPv6 }

/// <summary>
/// An internal destination as a connection's transport checks it when it connects (<see cref="GuardedConnector.ConnectListedAsync"/>):
/// exactly <see cref="Host"/> (normalised) on <see cref="Port"/>, and only at <see cref="Addresses"/>, the addresses pinned when an
/// admin allowed it. Built for one use of a connection from the org's entry (<see cref="Of"/>), or for a candidate being checked; never
/// from anything a request carries.
/// </summary>
public sealed record ApprovedDestination(string Host, int Port, IReadOnlyList<IPAddress> Addresses, bool AllowSelfHost = false)
{
    /// <summary>The destination <paramref name="entry"/> allows. A pinned address that does not read as one is dropped, so it pins nothing.</summary>
    public static ApprovedDestination Of(InternalDestination entry) =>
        new(entry.Host, entry.Port, [.. entry.Addresses.Select(a => IPAddress.TryParse(a, out var ip) ? Reach.Standard(ip) : null).OfType<IPAddress>()], entry.AllowSelfHost);
}

/// <summary>
/// Opens the connections <c>web_fetch</c> makes, and only to public addresses. It looks the host up once, refuses
/// unless every address it got is public (or an admin allowed the host), and then dials an address it just checked,
/// never the name. Because nothing is looked up between the check and the connection, a name whose answer changes
/// (DNS rebinding) cannot slip a private address in. A host that is already an address is checked the same way,
/// without a lookup. Every address, allowed host or not, must also clear <paramref name="floor"/>: loopback,
/// link-local, the core's own networks and the machine it runs on are never dialled, whatever an admin listed.
/// A connection's transport uses it too: <see cref="ConnectAsync"/> for a public origin, and <see cref="ConnectListedAsync"/>, which
/// only that transport calls, for an origin the org listed as an internal destination.
/// </summary>
/// <param name="resolver">How names are looked up.</param>
/// <param name="allowHosts">
/// Hosts an admin chose to allow on the LAN. Entries and incoming hosts are normalised alike (see
/// <see cref="NormaliseHost"/>) and then must match exactly: no wildcards, and no subdomains.
/// </param>
/// <param name="dial">Opens a connection to one checked address; <see cref="DialAsync"/> in production.</param>
/// <param name="floor">The addresses never dialled, allowed host or not.</param>
/// <param name="ipv4Only">
/// When true, IPv6 answers are dropped after every answer was checked: an IPv6 literal, or a name with no IPv4 answer,
/// is refused as <see cref="FetchRefusal.IPv6"/>. An IPv4-mapped address counts as IPv4.
/// </param>
public sealed class GuardedConnector(IHostResolver resolver, IReadOnlySet<string> allowHosts, Func<IPEndPoint, CancellationToken, ValueTask<Stream>> dial, GuardFloor floor, bool ipv4Only = false)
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
    public async ValueTask<Stream> ConnectAsync(string host, int port, CancellationToken ct, bool allowIpv6 = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        var name = host.Length > 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;

        IPAddress[] addresses = IPAddress.TryParse(name, out var literal)
            ? [literal]
            : await resolver.ResolveAsync(name, ct);

        if (addresses.Length == 0)
            throw new FetchRefusedException($"{host} has no address, so web_fetch can't connect to it.", FetchRefusal.NoAddress);
        var allowed = NormaliseHost(name) is { } normal && _allowHosts.Contains(normal);
        // The floor first, for every address and every host: an admin's list never reaches past it.
        var onFloor = addresses.Any(floor.Refuses);
        if (onFloor || (!allowed && !addresses.All(UrlGuard.IsPublic)))
            throw new FetchRefusedException($"{host} is on the local network or is a special address, so web_fetch won't connect to it.", FetchRefusal.Local, onFloor);
        return await DialCheckedAsync(host, addresses, port, ct, allowIpv6);
    }

    /// <summary>
    /// A connection to <paramref name="host"/> on <paramref name="port"/> as the internal destination <paramref name="destination"/>
    /// allows it: the host (normalised) and the port must be the destination's own, and every address the host answers now (a literal
    /// answers itself) must be one pinned when it was allowed and none the floor refuses. So a name that answers anything else now (DNS
    /// rebinding, a device that moved) is not reached, and a listed destination never reaches past the floor. Nothing is looked up
    /// between the check and the dial. Throws <see cref="FetchRefusedException"/> when it is not allowed; lookup and connection failures
    /// are thrown as they are.
    /// </summary>
    public async ValueTask<Stream> ConnectListedAsync(string host, int port, ApprovedDestination destination, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentNullException.ThrowIfNull(destination);
        var name = host.Length > 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;
        if (NormaliseHost(name) is not { } normal || normal != NormaliseHost(destination.Host) || port != destination.Port)
            throw new FetchRefusedException($"{host}:{port} is not the destination that was allowed.", FetchRefusal.Local);

        // The host as the destination records it is what is looked up: a spelling that reads as an address once normalised is that address.
        IPAddress[] addresses = IPAddress.TryParse(normal, out var literal)
            ? [literal]
            : await resolver.ResolveAsync(normal, ct);
        if (addresses.Length == 0)
            throw new FetchRefusedException($"{host} has no address, so it can't be connected to.", FetchRefusal.NoAddress);
        var onFloor = addresses.Any(a => floor.Refuses(a, destination.AllowSelfHost));
        if (onFloor || addresses.Any(a => !destination.Addresses.Contains(Reach.Standard(a))))
            throw new FetchRefusedException($"{host}:{port} is not at an address it was allowed at, or is a special address.", FetchRefusal.Local, onFloor);
        return await DialCheckedAsync(host, addresses, port, ct, allowIpv6: true);
    }

    // Every address here was checked by the caller; only IPv4 ones when the connector is IPv4-only (unless explicitly allowlisted).
    private async ValueTask<Stream> DialCheckedAsync(string host, IPAddress[] addresses, int port, CancellationToken ct, bool allowIpv6 = false)
    {
        if (ipv4Only && !allowIpv6)
        {
            addresses = [.. addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork || a.IsIPv4MappedToIPv6)];
            if (addresses.Length == 0)
                throw new FetchRefusedException($"{host}: IPv6 addresses aren't reached; the name needs an IPv4 address.", FetchRefusal.IPv6);
        }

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
