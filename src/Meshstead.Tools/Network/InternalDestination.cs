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
    /// An entry, built and not stored, with a fresh id, for <paramref name="host"/> (normalised) on <paramref name="port"/>, pinned to
    /// what <see cref="Reach.Classify"/> passed as internal for it (<paramref name="reach"/>). A literal address answers itself, so its
    /// pin must be exactly that address. Throws when the host is not a host, the port is not one, or a literal's pin is anything else.
    /// </summary>
    public static InternalDestination Of(Guid orgId, string host, int port, ReachVerdict.Internal reach, Guid allowedBy, DateTimeOffset at,
        Guid? fromThread = null)
    {
        var normal = GuardedConnector.NormaliseHost(host) ?? throw new ArgumentException("An internal destination needs a host.", nameof(host));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), port, "An internal destination needs a port from 1 to 65535.");
        ArgumentNullException.ThrowIfNull(reach);
        if (IPAddress.TryParse(normal, out var literal) && !reach.Addresses.SequenceEqual([Reach.Standard(literal)]))
            throw new ArgumentException("A literal address is pinned to itself and nothing else.", nameof(reach));
        return new()
        {
            Id = Guid.NewGuid(), OrgId = orgId, Host = normal, Port = port, Addresses = [.. reach.Addresses.Select(a => a.ToString())],
            AllowedBy = allowedBy, AllowedAt = at, FromThread = fromThread,
        };
    }

    /// <summary>
    /// An external (public-internet) destination allowed on a non-HTTPS port (e.g., an external database on <c>5432</c> or remote SSH on <c>22</c>).
    /// Carries no pinned addresses (<see cref="Addresses"/> is empty), so outbound connections still resolve DNS and enforce public-only + <see cref="GuardFloor"/>.
    /// </summary>
    public static InternalDestination OfPublic(Guid orgId, string host, int port, Guid allowedBy, DateTimeOffset at, Guid? fromThread = null)
    {
        var normal = GuardedConnector.NormaliseHost(host) ?? throw new ArgumentException("A destination needs a host.", nameof(host));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), port, "A destination needs a port from 1 to 65535.");
        return new()
        {
            Id = Guid.NewGuid(), OrgId = orgId, Host = normal, Port = port, Addresses = [],
            AllowedBy = allowedBy, AllowedAt = at, FromThread = fromThread,
        };
    }
}
