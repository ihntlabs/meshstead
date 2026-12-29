using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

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

    /// <summary>
    /// The clouds' platform addresses outside link-local: Alibaba Cloud's metadata (inside carrier NAT), Azure's
    /// WireServer (a public-looking address no network security group covers), and, over IPv6, AWS's metadata, EKS's
    /// Pod Identity Agent (which hands out IAM credentials), Google Cloud's metadata and Oracle Cloud's. Oracle Cloud
    /// Classic's 192.0.0.192 is in 192.0.0.0/24, refused whole. The IPv6 ones are unique-local, which an admin may
    /// otherwise list, so each is named here.
    /// </summary>
    /// <remarks>
    /// fd00:ec2::23: AWS EKS User Guide, "Set up the Amazon EKS Pod Identity Agent" ("the localhost IP address
    /// [fd00:ec2::23] for IPv6"). fd00:c1::a9fe:a9fe: cloud-init, cloudinit/sources/DataSourceOracle.py
    /// (IPV6_METADATA_ROOT = "http://[fd00:c1::a9fe:a9fe]/opc/v{version}/"); no Oracle page names it.
    /// </remarks>
    private static readonly IPAddress[] Metadata =
    [
        IPAddress.Parse("100.100.100.200"), IPAddress.Parse("168.63.129.16"),
        IPAddress.Parse("fd00:ec2::254"), IPAddress.Parse("fd00:ec2::23"),
        IPAddress.Parse("fd20:ce::254"), IPAddress.Parse("fd00:c1::a9fe:a9fe"),
    ];

    /// <summary>True when <paramref name="address"/> is one of this server's own <see cref="HostAddresses"/>.</summary>
    public bool IsHostAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return HostAddresses.Contains(AsIPv4IfMapped(address));
    }

    /// <summary>True when <paramref name="address"/> may never be dialled, allowed host or not.</summary>
    public bool Refuses(IPAddress address) => Refuses(address, allowSelfHost: false);

    /// <summary>
    /// True when <paramref name="address"/> may not be dialled. When <paramref name="allowSelfHost"/> is true,
    /// <see cref="HostAddresses"/> (this server's own address, explicitly opted into by an admin) is permitted,
    /// while special ranges (loopback, link-local, metadata, multicast) and <see cref="Subnets"/> remain refused.
    /// </summary>
    public bool Refuses(IPAddress address, bool allowSelfHost)
    {
        ArgumentNullException.ThrowIfNull(address);
        var a = AsIPv4IfMapped(address);
        if (IsSpecial(a)) return true;
        if (!allowSelfHost && HostAddresses.Contains(a)) return true;
        foreach (var (network, prefix) in Subnets)
            if (InSubnet(a, network, prefix)) return true;
        return false;
    }

    private static IPAddress AsIPv4IfMapped(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;

    internal static bool IsSpecial(IPAddress a)
    {
        if (Metadata.Contains(a)) return true;
        var b = a.GetAddressBytes();
        if (a.AddressFamily == AddressFamily.InterNetwork)
            return b[0] == 0                         // 0.0.0.0/8: unspecified, "this network"
                || b[0] == 127                       // loopback
                || (b[0] == 169 && b[1] == 254)      // link-local, and the metadata address 169.254.169.254
                || (b[0] == 192 && b[1] == 0 && b[2] == 0) // 192.0.0.0/24, protocol assignments (Oracle Classic's metadata)
                || b[0] >= 224;                      // multicast (224/4), reserved (240/4) and broadcast
        if (a.AddressFamily != AddressFamily.InterNetworkV6) return true;
        if (a.ScopeId != 0) return true;             // a zone ("%eth0") has meaning only on a local link
        // Only global unicast (2000::/3) and unique-local (fc00::/7, listable like the LAN) are ever dialled. That
        // leaves out, with no list to keep: ::/8 (unspecified, loopback, the IPv4-compatible and -translated forms),
        // NAT64 (64:ff9b::/96, 64:ff9b:1::/48), discard (100::/64), link-local and site-local (fe80::/9) and multicast.
        // The forms that carry an IPv4 address could reach any IPv4 address, the floor's own included. The documentation
        // ranges (2001:db8::/32 and 3fff::/20, as IPv4's TEST-NETs) carry none and reach nothing, so, like the
        // TEST-NETs, they are not the floor's: a listed host may resolve to one.
        if ((b[0] & 0xE0) != 0x20 && (b[0] & 0xFE) != 0xFC) return true;
        return (b[0] == 0x20 && b[1] == 0x02)                                // 6to4, 2002::/16
            || (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00); // Teredo, 2001::/32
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

    /// <summary>The floor from <c>Meshstead:Egress</c> in <paramref name="config"/> (see <see cref="From"/>).</summary>
    public static GuardFloor FromSettings(IConfiguration config) =>
        From(config.GetSection(Section).Get<GuardFloorOptions>() ?? new GuardFloorOptions());

    /// <summary>
    /// The floor from its settings. <see cref="GuardFloorOptions.HostAddresses"/> is the machine's addresses, separated
    /// by commas (compose passes <c>MESHSTEAD_HOST_ADDRESSES</c>). <see cref="GuardFloorOptions.FloorFromInterfaces"/>,
    /// when true, adds the networks of this process's own interfaces, read once, now. Compose sets it: inside the
    /// core's container those are the compose bridges. It is off by default because a core run on bare metal has the
    /// LAN among its interfaces, and the whole LAN would become "the core's own subnet". Throws when an entry is not
    /// one plain address, rather than run without the protection it was meant to give; the host checks the same at
    /// start (<see cref="GuardFloorOptionsCheck"/>), so a bad entry stops the boot, not a tool call.
    /// </summary>
    public static GuardFloor From(GuardFloorOptions options)
    {
        var subnets = options.FloorFromInterfaces ? ThisMachinesSubnets() : [];
        var hosts = ParseHostAddresses(options.HostAddresses, out _, out _) ?? throw new InvalidOperationException(Malformed(options.HostAddresses));
        return new GuardFloor(subnets, hosts);
    }

    /// <summary>Why <paramref name="value"/> can't be read as host addresses, or null when it can.</summary>
    internal static string? Malformed(string? value) =>
        ParseHostAddresses(value, out var bad, out var neverDialled) is not null ? null
        : neverDialled ? $"{Section}:HostAddresses entry {bad} is an IPv6 address that is never connected to anyway, so it protects nothing; list the address the machine is reached on, such as 192.168.1.50."
        : $"{Section}:HostAddresses must list IP addresses separated by commas, such as 192.168.1.50; entry {bad} isn't one.";

    private static HashSet<IPAddress>? ParseHostAddresses(string? value, out int bad, out bool neverDialled)
    {
        var entries = (value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var addresses = new HashSet<IPAddress>();
        for (var i = 0; i < entries.Length; i++)
        {
            // IPAddress.TryParse also reads "10.0.0" (10.0.0.0) and "0192.168.1.50" (8.0.0.11): only an IPv4 address
            // written as it reads back is taken as meant. An IPv6 entry the fixed ranges refuse anyway (::1, a zoned
            // fe80::1%eth0, or a form that carries an IPv4 address, such as ::192.168.1.50 or 64:ff9b::a00:b) protects
            // nothing, and the IPv4 address it seems to name stays reachable, so it is refused too. The mapped
            // "::ffff:192.168.1.50" is 192.168.1.50. An IPv4 entry in a fixed range (a 169.254 address from hostname -I) is
            // kept: it misleads no one, and it should not stop the boot.
            var parsed = IPAddress.TryParse(entries[i], out var address);
            neverDialled = parsed && address!.AddressFamily == AddressFamily.InterNetworkV6 && !address.IsIPv4MappedToIPv6 && IsSpecial(address);
            if (!parsed || neverDialled || (address!.AddressFamily == AddressFamily.InterNetwork && address.ToString() != entries[i]))
            {
                bad = i + 1;
                return null;
            }
            addresses.Add(address);
        }
        bad = 0;
        neverDialled = false;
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

/// <summary>The settings of <see cref="GuardFloor"/>, from <c>Meshstead:Egress</c>.</summary>
public sealed class GuardFloorOptions
{
    /// <summary>The addresses of the machine Meshstead runs on, separated by commas; empty for none.</summary>
    public string? HostAddresses { get; set; }

    /// <summary>Whether the networks of this process's own interfaces are refused. Off by default (bare metal).</summary>
    public bool FloorFromInterfaces { get; set; }
}

/// <summary>Checks <see cref="GuardFloorOptions"/> when the host starts, so a bad host address stops the boot.</summary>
public sealed class GuardFloorOptionsCheck : IValidateOptions<GuardFloorOptions>
{
    public ValidateOptionsResult Validate(string? name, GuardFloorOptions options) =>
        GuardFloor.Malformed(options.HostAddresses) is { } why ? ValidateOptionsResult.Fail(why) : ValidateOptionsResult.Success;
}
