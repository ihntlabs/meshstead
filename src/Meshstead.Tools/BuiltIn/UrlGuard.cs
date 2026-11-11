using System.Net;
using System.Net.Sockets;

namespace Meshstead.Tools;

/// <summary>
/// Decides which addresses <c>web_fetch</c> may connect to. Only addresses on the public internet pass: nothing on
/// this machine, on the home network, or in the special ranges a cloud or a router uses for itself. When in doubt
/// it says no.
/// </summary>
public static class UrlGuard
{
    /// <summary>
    /// True when <paramref name="address"/> is an ordinary public internet address. False for loopback,
    /// <c>0.0.0.0/8</c>, private ranges (10/8, 172.16/12, 192.168/16), link-local (169.254/16, fe80::/10), carrier
    /// NAT (100.64/10), unique-local (fc00::/7), unspecified, multicast and broadcast, NAT64 (<c>64:ff9b::/96</c>),
    /// 6to4 (<c>2002::/16</c>), the documentation ranges (TEST-NET-1/2/3, <c>2001:db8::/32</c>), a few other special ranges, any IPv6 address with a zone, and the IPv4-mapped form
    /// of any of the IPv4 addresses it refuses.
    /// </summary>
    public static bool IsPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => IsPublicV4(address.GetAddressBytes()),
            AddressFamily.InterNetworkV6 => IsPublicV6(address),
            _ => false,
        };
    }

    private static bool IsPublicV4(byte[] b)
    {
        return !(
            b[0] == 0                                   // 0.0.0.0/8: "this network", including 0.0.0.0
            || b[0] == 10                               // 10/8 private
            || b[0] == 127                              // loopback
            || (b[0] == 100 && (b[1] & 0xC0) == 64)     // 100.64/10 carrier NAT
            || (b[0] == 169 && b[1] == 254)             // 169.254/16 link-local, and the cloud metadata address
            || (b[0] == 172 && (b[1] & 0xF0) == 16)     // 172.16/12 private
            || (b[0] == 192 && b[1] == 168)             // 192.168/16 private
            || (b[0] == 192 && b[1] == 0 && b[2] == 0)  // 192.0.0/24 protocol assignments
            || (b[0] == 192 && b[1] == 0 && b[2] == 2)  // 192.0.2/24 TEST-NET-1
            || (b[0] == 198 && b[1] == 51 && b[2] == 100) // 198.51.100/24 TEST-NET-2
            || (b[0] == 203 && b[1] == 0 && b[2] == 113)  // 203.0.113/24 TEST-NET-3
            || (b[0] == 198 && (b[1] & 0xFE) == 18)     // 198.18/15 network testing
            || b[0] >= 224);                            // multicast (224/4), reserved (240/4) and broadcast
    }

    private static bool IsPublicV6(IPAddress address)
    {
        // A zone index ("fe80::1%eth0") only has meaning on a local link.
        if (address.ScopeId != 0) return false;

        // ::ffff:a.b.c.d is the IPv4 address a.b.c.d: judge it as that.
        if (address.IsIPv4MappedToIPv6) return IsPublicV4(address.MapToIPv4().GetAddressBytes());

        var b = address.GetAddressBytes();

        // Only global unicast (2000::/3) is public. That leaves out ::/8 (unspecified, loopback, the IPv4-compatible
        // and IPv4-translated forms), NAT64 (64:ff9b::/96 and 64:ff9b:1::/48), discard (100::/64), unique-local
        // (fc00::/7), link-local and site-local (fe80::/9) and multicast (ff00::/8).
        if ((b[0] & 0xE0) != 0x20) return false;

        // Within it, the forms that carry an IPv4 address or are not routed.
        if (b[0] == 0x20 && b[1] == 0x02) return false;                               // 6to4, 2002::/16
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00) return false; // Teredo, 2001::/32
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return false; // documentation, 2001:db8::/32
        return true;
    }
}
