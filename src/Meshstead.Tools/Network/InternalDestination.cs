using System.Net;

namespace Meshstead.Tools;

/// <summary>
/// One address on the org's local network that Meshstead may reach: exactly <see cref="Host"/> on <see cref="Port"/>, for which the
/// private-address refusal is lifted, and nothing else. No ranges, no wildcards, no "all ports". The connector floor
/// (<see cref="GuardFloor"/>) still refuses loopback, link-local, the metadata addresses, the core's own subnets and the machine
/// Meshstead runs on, listed or not. <see cref="Addresses"/> are the addresses <see cref="Host"/> answered when it was allowed (a
/// literal address answers itself), in standard form: a name that later answers anything else is not reached.
/// <para>
/// Made by an admin (<see cref="AllowedBy"/>), from a chat (<see cref="FromThread"/>, when there was one); its audit rows are
/// <see cref="DestinationAudit"/>. One per org, host and port (<see cref="InternalDestinations.UniqueIndex"/>). Read only through
/// <see cref="InternalDestinations"/>.
/// </para>
/// </summary>
public sealed class InternalDestination
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }

    /// <summary>The host, normalised (<see cref="GuardedConnector.NormaliseHost"/>): lower case, no trailing dot, an address in standard form.</summary>
    public string Host { get; set; } = "";

    public int Port { get; set; }

    /// <summary>The addresses pinned when it was allowed, each in standard form (an IPv4-mapped address as IPv4), once each.</summary>
    public List<string> Addresses { get; set; } = [];

    public Guid AllowedBy { get; set; }
    public DateTimeOffset AllowedAt { get; set; }
    public Guid? FromThread { get; set; }

    /// <summary>
    /// An entry, built and not stored, with a fresh id: <paramref name="host"/> normalised and <paramref name="addresses"/> in standard
    /// form. Throws when the host is not a host, the port is not one, or there is no address to pin.
    /// </summary>
    public static InternalDestination Of(Guid orgId, string host, int port, IEnumerable<IPAddress> addresses, Guid allowedBy, DateTimeOffset at,
        Guid? fromThread = null)
    {
        var normal = GuardedConnector.NormaliseHost(host) ?? throw new ArgumentException("An internal destination needs a host.", nameof(host));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), port, "An internal destination needs a port from 1 to 65535.");
        ArgumentNullException.ThrowIfNull(addresses);
        List<string> pinned = [.. addresses.Select(a => Reach.Standard(a).ToString()).Distinct(StringComparer.Ordinal)];
        if (pinned.Count == 0) throw new ArgumentException("An internal destination pins at least one address.", nameof(addresses));
        return new()
        {
            Id = Guid.NewGuid(), OrgId = orgId, Host = normal, Port = port, Addresses = pinned,
            AllowedBy = allowedBy, AllowedAt = at, FromThread = fromThread,
        };
    }
}
