using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;

namespace Meshstead.Tools;

/// <summary>
/// The addresses <see cref="GuardedConnector"/> never dials, whatever an admin allowed: what no allowed host may be
/// (egress §2, "the connector floor"). That is loopback, unspecified, link-local (with the cloud metadata address
/// 169.254.169.254), multicast and the other ranges no host has, the clouds' other metadata addresses, every address in
/// <see cref="Subnets"/> (the core's own networks) and every address in <see cref="HostAddresses"/> (the machine
/// Meshstead runs on), even a public one. An IPv4-mapped IPv6 address is judged as the IPv4 address it carries.
/// </summary>
/// <remarks>
/// It is built once, at start, from <c>Meshstead:Egress</c> (<see cref="FromSettings"/>). Ordinary LAN addresses
/// (10/8, 172.16/12, 192.168/16, carrier NAT, unique-local) are not in it: an admin may still list a LAN host for
/// <c>web_fetch</c>, and an unlisted host is held to <see cref="UrlGuard.IsPublic"/> as before.
/// </remarks>
public sealed class GuardFloor(IReadOnlyList<(IPAddress Network, int Prefix)> subnets, IReadOnlySet<IPAddress> hostAddresses)
{
    /// <summary>The settings section the floor is read from.</summary>
    public const string Section = "Meshstead:Egress";

    /// <summary>
    /// Only the fixed ranges: no subnets and no host addresses. What a core gets with neither setting, and what a test
    /// gets that is not about them.
    /// </summary>
    public static GuardFloor None { get; } = new([], new HashSet<IPAddress>());

    /// <summary>Networks whose every address is refused, each as its network address and prefix length.</summary>
    public IReadOnlyList<(IPAddress Network, int Prefix)> Subnets { get; } = [.. subnets.Select(s => (AsIPv4IfMapped(s.Network), s.Prefix))];

    /// <summary>The machine Meshstead runs on (<c>MESHSTEAD_HOST_ADDRESSES</c>): refused even when public.</summary>
    public IReadOnlySet<IPAddress> HostAddresses { get; } = hostAddresses.Select(AsIPv4IfMapped).ToHashSet();

    /// <summary>The clouds' instance metadata addresses outside link-local: Alibaba Cloud's, and AWS's and Google Cloud's over IPv6.</summary>
    private static readonly IPAddress[] Metadata =
        [IPAddress.Parse("100.100.100.200"), IPAddress.Parse("fd00:ec2::254"), IPAddress.Parse("fd20:ce::254")];

    /// <summary>True when <paramref name="address"/> may never be dialled, allowed host or not.</summary>
    public bool Refuses(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var a = AsIPv4IfMapped(address);
        if (IsSpecial(a)) return true;
        if (HostAddresses.Contains(a)) return true;
        foreach (var (network, prefix) in Subnets)
            if (InSubnet(a, network, prefix)) return true;
        return false;
    }

    private static IPAddress AsIPv4IfMapped(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;

    private static bool IsSpecial(IPAddress a)
    {
        if (Metadata.Contains(a)) return true;
        var b = a.GetAddressBytes();
        if (a.AddressFamily == AddressFamily.InterNetwork)
            return b[0] == 0                         // 0.0.0.0/8: unspecified, "this network"
                || b[0] == 127                       // loopback
                || (b[0] == 169 && b[1] == 254)      // link-local, and the metadata address 169.254.169.254
                || b[0] >= 224;                      // multicast (224/4), reserved (240/4) and broadcast
        if (a.AddressFamily != AddressFamily.InterNetworkV6) return true;
        return a.ScopeId != 0                        // a zone ("%eth0") has meaning only on a local link
            || b.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0 // ::/96: unspecified, loopback, the IPv4-compatible forms
            || (b[0] == 0xfe && (b[1] & 0x80) == 0x80)       // fe80::/9: link-local and the old site-local
            || b[0] == 0xff;                                 // multicast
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

    /// <summary>
    /// The floor from <c>Meshstead:Egress</c>. <c>HostAddresses</c> is the machine's addresses, separated by commas
    /// (compose passes <c>MESHSTEAD_HOST_ADDRESSES</c>). <c>FloorFromInterfaces</c>, when <c>true</c>, adds the
    /// networks of this process's own interfaces, read once, now. Compose sets it: inside the core's container those
    /// are the compose bridges. It is off by default because a core run on bare metal has the LAN among its
    /// interfaces, and the whole LAN would become "the core's own subnet". Throws when an entry is not one plain
    /// address, rather than run without the protection it was meant to give.
    /// </summary>
    public static GuardFloor FromSettings(IConfiguration config)
    {
        var section = config.GetSection(Section);
        var subnets = section.GetValue<bool>("FloorFromInterfaces") ? ThisMachinesSubnets() : [];
        return new GuardFloor(subnets, ParseHostAddresses(section["HostAddresses"]));
    }

    private static HashSet<IPAddress> ParseHostAddresses(string? value)
    {
        var entries = (value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var addresses = new HashSet<IPAddress>();
        for (var i = 0; i < entries.Length; i++)
        {
            // IPAddress.TryParse also reads "10.0.0" (10.0.0.0) and "010.0.0.11" (8.0.0.11): only an IPv4 address
            // written as it reads back, or an IPv6 address, is taken as meant.
            if (!IPAddress.TryParse(entries[i], out var address)
                || (address.AddressFamily == AddressFamily.InterNetwork && address.ToString() != entries[i]))
                throw new InvalidOperationException(
                    $"{Section}:HostAddresses must list IP addresses separated by commas, such as 10.0.0.11; entry {i + 1} isn't one.");
            addresses.Add(address);
        }
        return addresses;
    }

    /// <summary>Each unicast address of this machine's interfaces, other than loopback's, with its prefix length.</summary>
    private static List<(IPAddress Network, int Prefix)> ThisMachinesSubnets() =>
        [.. NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(u => u.PrefixLength > 0)
            .Select(u => (u.Address, u.PrefixLength))];
}
