using System.Net;

namespace Meshstead.Tools;

/// <summary>Why an address can't be given a credential (<see cref="Reach.Classify"/>). Never stored.</summary>
public enum ReachRefusal
{
    /// <summary>The name has no address.</summary>
    NoAddress,

    /// <summary>The name answers both public and non-public addresses.</summary>
    Mixed,

    /// <summary>An address is one the connector never dials (<see cref="GuardFloor"/>), listed or not.</summary>
    Floor,

    /// <summary>Every address is public, and the origin is plain http.</summary>
    HttpToPublic,
}

/// <summary>What <see cref="Reach.Classify"/> found: a public origin, an internal one with the addresses it would be pinned to, or a refusal.</summary>
public abstract record ReachVerdict
{
    private ReachVerdict() { }

    /// <summary>Every address is public, none is in the floor, and the origin is https: the public rules apply, no list entry.</summary>
    public sealed record Public : ReachVerdict;

    /// <summary>
    /// Every address is on the local network (not public) and none is in the floor: listable as an internal destination, pinned
    /// to <see cref="Addresses"/>, each in its standard form (an IPv4-mapped address as the IPv4 address it carries), once each.
    /// Only <see cref="Reach.Classify"/> makes one, so an entry (<see cref="InternalDestination.Of"/>) pins only what it passed.
    /// </summary>
    public sealed record Internal : ReachVerdict
    {
        internal Internal(IReadOnlyList<IPAddress> addresses) => Addresses = addresses;

        public IReadOnlyList<IPAddress> Addresses { get; }
    }

    /// <summary>Not reached, for <see cref="Why"/>.</summary>
    public sealed record Refused(ReachRefusal Why) : ReachVerdict;
}

/// <summary>
/// Where an origin's addresses are: on the internet, on the local network (an internal destination, which an admin may list),
/// or nowhere a credential may go. The floor (<see cref="GuardFloor"/>: loopback, link-local, the metadata addresses, the core's
/// own subnets, the machine Meshstead runs on) is judged first, for every address, so nothing it refuses is ever listed.
/// </summary>
public static class Reach
{
    /// <summary>
    /// The verdict for an origin over https (<paramref name="https"/>) or plain http whose host answered <paramref name="addresses"/>
    /// (a literal address answers itself). <see cref="ReachVerdict.Public"/> when every address is public and none is refused by
    /// <paramref name="floor"/>; <see cref="ReachVerdict.Internal"/> when every address is not public and none is refused by it;
    /// otherwise <see cref="ReachVerdict.Refused"/>: <see cref="ReachRefusal.NoAddress"/>, <see cref="ReachRefusal.Floor"/>,
    /// <see cref="ReachRefusal.HttpToPublic"/> (public, and not https) or <see cref="ReachRefusal.Mixed"/>.
    /// </summary>
    public static ReachVerdict Classify(bool https, IReadOnlyList<IPAddress> addresses, GuardFloor floor) =>
        Classify(https, addresses, floor, allowSelfHost: false);

    /// <summary>
    /// Like <see cref="Classify(bool, IReadOnlyList{IPAddress}, GuardFloor)"/>, with optional <paramref name="allowSelfHost"/>
    /// to permit an admin-approved destination that resolves to this server's own host address.
    /// </summary>
    public static ReachVerdict Classify(bool https, IReadOnlyList<IPAddress> addresses, GuardFloor floor, bool allowSelfHost)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        ArgumentNullException.ThrowIfNull(floor);
        if (addresses.Count == 0) return new ReachVerdict.Refused(ReachRefusal.NoAddress);
        // The floor first, for every address: one the connector never dials refuses the whole name, whatever else it answers.
        if (addresses.Any(a => floor.Refuses(a, allowSelfHost))) return new ReachVerdict.Refused(ReachRefusal.Floor);
        if (addresses.All(UrlGuard.IsPublic))
            return https ? new ReachVerdict.Public() : new ReachVerdict.Refused(ReachRefusal.HttpToPublic);
        if (addresses.All(a => !UrlGuard.IsPublic(a)))
            return new ReachVerdict.Internal([.. addresses.Select(Standard).Distinct()]);
        return new ReachVerdict.Refused(ReachRefusal.Mixed);
    }

    /// <summary>An address as it is pinned and compared: an IPv4-mapped one as the IPv4 address it carries.</summary>
    internal static IPAddress Standard(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>The sentence a person reads for <paramref name="why"/>, naming the host and port as they gave them.</summary>
    public static string Says(ReachRefusal why, string host, int port) => why switch
    {
        ReachRefusal.NoAddress => $"{host} has no address. Check the name, or use the IP address.",
        ReachRefusal.Mixed => $"{host} points both to your local network and to the internet, so Meshstead won't send a token to it. Use the IP address.",
        ReachRefusal.Floor => $"Meshstead can't reach {host}:{port}: it is this server's own address, or a special address.",
        ReachRefusal.HttpToPublic => $"{host} is on the internet, so use https: plain http would send the token in the clear.",
        _ => throw new ArgumentOutOfRangeException(nameof(why), why, null),
    };
}
