using System.Net;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Network;

/// <summary>
/// Where an origin's addresses are (HA-first plan, Task D1): on the internet, on the local network (listable as an internal
/// destination, pinned to its addresses), or nowhere a credential may go. The floor is judged first, for every address.
/// </summary>
public class ReachTests
{
    /// <summary>
    /// A core inside compose: its bridges (172.20/16, 172.22/16, 172.23/16) and the machine it runs on, at a LAN address and at a
    /// public one, as <c>FloorFromInterfaces</c> and <c>MESHSTEAD_HOST_ADDRESSES</c> would give it.
    /// </summary>
    private static readonly GuardFloor Floor = new(
        [(IPAddress.Parse("172.20.0.0"), 16), (IPAddress.Parse("172.22.0.0"), 16), (IPAddress.Parse("172.23.0.0"), 16)],
        new HashSet<IPAddress> { IPAddress.Parse("10.0.0.11"), IPAddress.Parse("93.184.216.40") });

    private const string PublicV6 = "2606:2800:220:1:248:1893:25c8:1946";

    private static string Describe(ReachVerdict verdict) => verdict switch
    {
        ReachVerdict.Public => "Public",
        ReachVerdict.Internal i => "Internal " + string.Join(",", i.Addresses),
        ReachVerdict.Refused r => r.Why.ToString(),
        _ => throw new InvalidOperationException(verdict.ToString()),
    };

    [Theory]
    // The control: a LAN address over plain http is internal, pinned to itself.
    [InlineData(false, "10.0.0.20", "Internal 10.0.0.20")]
    [InlineData(true, "10.0.0.20", "Internal 10.0.0.20")]
    [InlineData(true, "93.184.216.34", "Public")]
    [InlineData(false, "93.184.216.34", "HttpToPublic")]
    [InlineData(true, PublicV6, "Public")]
    [InlineData(false, PublicV6, "HttpToPublic")]
    [InlineData(true, "::ffff:93.184.216.34", "Public")]
    // A name answering both the LAN and the internet: neither list nor public rules may have it.
    [InlineData(false, "10.0.0.20 93.184.216.34", "Mixed")]
    [InlineData(true, "10.0.0.20 93.184.216.34", "Mixed")]
    [InlineData(true, "93.184.216.34 10.0.0.20", "Mixed")]
    // The floor, listed or not: loopback, link-local and the metadata address, a compose bridge, the machine Meshstead runs on.
    [InlineData(false, "127.0.0.1", "Floor")]
    [InlineData(false, "169.254.169.254", "Floor")]
    [InlineData(false, "172.22.0.3", "Floor")]
    [InlineData(false, "10.0.0.11", "Floor")]
    [InlineData(true, "93.184.216.40", "Floor")]
    [InlineData(false, "0.0.0.0", "Floor")]
    [InlineData(false, "100.100.100.200", "Floor")]
    [InlineData(false, "fd00:ec2::254", "Floor")]
    // One floor address among LAN ones refuses the whole name, as it would refuse the connection.
    [InlineData(false, "10.0.0.20 127.0.0.1", "Floor")]
    [InlineData(false, "10.0.0.20 10.0.0.11", "Floor")]
    [InlineData(true, "93.184.216.34 172.20.0.2", "Floor")]
    // IPv6 forms that carry an IPv4 address, and zones: judged as what they reach.
    [InlineData(false, "::ffff:127.0.0.1", "Floor")]
    [InlineData(false, "::ffff:10.0.0.11", "Floor")]
    [InlineData(false, "::127.0.0.1", "Floor")]
    [InlineData(false, "64:ff9b::7f00:1", "Floor")]
    [InlineData(false, "2002:7f00:1::1", "Floor")]
    [InlineData(false, "2001::1", "Floor")]
    [InlineData(false, "::1", "Floor")]
    [InlineData(false, "fe80::1%2", "Floor")]
    [InlineData(false, "fd00::5%2", "Floor")]
    // Listable: unique-local and carrier NAT, as the LAN.
    [InlineData(false, "fd00::5", "Internal fd00::5")]
    [InlineData(false, "100.64.0.7", "Internal 100.64.0.7")]
    // Pinned in standard form, once: the IPv4-mapped form is the IPv4 address it carries.
    [InlineData(false, "::ffff:10.0.0.20", "Internal 10.0.0.20")]
    [InlineData(false, "10.0.0.20 ::ffff:10.0.0.20", "Internal 10.0.0.20")]
    [InlineData(false, "10.0.0.20 10.0.0.21", "Internal 10.0.0.20,10.0.0.21")]
    // IPv4 literals in decimal, octal and hex forms are the addresses they parse to.
    [InlineData(false, "2130706433", "Floor")]
    [InlineData(false, "0x7f.1", "Floor")]
    [InlineData(false, "0177.0.0.1", "Floor")]
    [InlineData(false, "0x0a.0.0.20", "Internal 10.0.0.20")]
    [InlineData(false, "012.0.0.20", "Internal 10.0.0.20")]
    [InlineData(false, "167772180", "Internal 10.0.0.20")]
    // No address at all.
    [InlineData(false, "", "NoAddress")]
    [InlineData(true, "", "NoAddress")]
    public void an_origin_is_public_internal_or_refused(bool https, string answered, string expected)
    {
        // Given the addresses the origin's host answered (a literal answers itself)
        IPAddress[] addresses = [.. answered.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(IPAddress.Parse)];

        // When it is classified against the compose floor
        var verdict = Reach.Classify(https, addresses, Floor);

        // Then
        Describe(verdict).ShouldBe(expected);
    }

    [Fact]
    public void with_no_floor_configured_the_fixed_ranges_still_refuse()
    {
        // Given a core with neither setting: no subnets and no host addresses
        // When / Then: loopback and metadata are refused by the fixed ranges alone; a LAN address and a compose-looking one are internal.
        Describe(Reach.Classify(false, [IPAddress.Loopback], GuardFloor.None)).ShouldBe("Floor");
        Describe(Reach.Classify(false, [IPAddress.Parse("169.254.169.254")], GuardFloor.None)).ShouldBe("Floor");
        Describe(Reach.Classify(false, [IPAddress.Parse("172.22.0.3")], GuardFloor.None)).ShouldBe("Internal 172.22.0.3");
    }

    [Theory]
    [InlineData(ReachRefusal.NoAddress, "ha.example has no address. Check the name, or use the IP address.")]
    [InlineData(ReachRefusal.Mixed, "ha.example points both to your local network and to the internet, so Meshstead won't send a token to it. Use the IP address.")]
    [InlineData(ReachRefusal.Floor, "Meshstead can't reach ha.example:8123: it is this server's own address, or a special address.")]
    [InlineData(ReachRefusal.HttpToPublic, "ha.example is on the internet, so use https: plain http would send the token in the clear.")]
    public void each_refusal_has_its_sentence(ReachRefusal why, string sentence) =>
        Reach.Says(why, "ha.example", 8123).ShouldBe(sentence);

    [Fact]
    public void every_refusal_has_a_sentence() =>
        Enum.GetValues<ReachRefusal>().Select(r => Reach.Says(r, "h", 1)).ShouldAllBe(s => !string.IsNullOrWhiteSpace(s));
}
