using System.Net;
using Meshstead.Tools;

namespace Meshstead.Core.Tests;

public class UrlGuardTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("0.1.2.3")]
    [InlineData("10.0.0.11")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    [InlineData("224.0.0.1")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("fe80::1")]
    [InlineData("fc00::1")]
    [InlineData("fd12:3456::1")]
    [InlineData("ff02::1")]
    [InlineData("::ffff:10.0.0.11")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("64:ff9b::a00:b")]  // 10.0.0.11 through NAT64
    [InlineData("2002:a00:b::1")]   // 10.0.0.11 through 6to4
    // Beyond the brief's list: other ranges no public page lives on.
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("::a00:b")]          // the old IPv4-compatible form of 10.0.0.11
    [InlineData("::ffff:0:a00:b")]   // the IPv4-translated form of 10.0.0.11
    [InlineData("64:ff9b:1::a00:b")] // local-use NAT64
    [InlineData("2001::a00:b")]      // Teredo
    [InlineData("2001:db8::1")]      // documentation
    [InlineData("fec0::1")]          // old site-local
    [InlineData("100::1")]           // discard
    [InlineData("192.0.0.1")]
    [InlineData("198.18.0.1")]
    [InlineData("240.0.0.1")]
    [InlineData("192.0.2.1")]       // TEST-NET-1
    [InlineData("198.51.100.7")]    // TEST-NET-2
    [InlineData("203.0.113.255")]   // TEST-NET-3
    [InlineData("::ffff:203.0.113.1")]
    public void lan_and_special_addresses_are_not_public(string address) =>
        UrlGuard.IsPublic(IPAddress.Parse(address)).ShouldBeFalse(address);

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("172.32.0.1")]
    [InlineData("100.63.255.255")]
    [InlineData("2606:4700:4700::1111")]
    // Beyond the brief's list: the mapped form of a public address is that address.
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("100.128.0.1")]
    [InlineData("172.15.255.255")]
    [InlineData("198.20.0.1")]
    [InlineData("192.0.3.1")]
    [InlineData("198.51.101.1")]
    [InlineData("203.0.114.1")]
    public void ordinary_addresses_are_public(string address) =>
        UrlGuard.IsPublic(IPAddress.Parse(address)).ShouldBeTrue(address);

    [Fact]
    public void an_address_with_a_zone_is_not_public()
    {
        // A zone index only means something on the local link.
        UrlGuard.IsPublic(new IPAddress(IPAddress.Parse("fe80::1").GetAddressBytes(), scopeid: 2)).ShouldBeFalse();
        UrlGuard.IsPublic(new IPAddress(IPAddress.Parse("2606:4700:4700::1111").GetAddressBytes(), scopeid: 2)).ShouldBeFalse();
    }
}
