using System.Net;
using System.Net.Sockets;
using Meshstead.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Meshstead.Core.Tests;

public class GuardedConnectorTests
{
    /// <summary>Answers from a script: each host's list of answers, the last repeated. Counts its lookups.</summary>
    private sealed class ScriptedResolver : IHostResolver
    {
        private readonly Dictionary<string, IPAddress[][]> _answers = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Lookups { get; } = [];

        public ScriptedResolver Answer(string host, params string[][] answers)
        {
            _answers[host] = [.. answers.Select(a => a.Select(IPAddress.Parse).ToArray())];
            return this;
        }

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            var n = Lookups.Count(h => h == host);
            Lookups.Add(host);
            if (!_answers.TryGetValue(host, out var answers))
                throw new SocketException((int)SocketError.HostNotFound);
            return Task.FromResult(answers[Math.Min(n, answers.Length - 1)]);
        }
    }

    private sealed class RecordingDial
    {
        public List<IPEndPoint> Calls { get; } = [];

        /// <summary>When true every dial fails, so the connector tries each address it would dial, in order.</summary>
        public bool Refuse { get; init; }

        public ValueTask<Stream> DialAsync(IPEndPoint endpoint, CancellationToken ct)
        {
            Calls.Add(endpoint);
            return Refuse
                ? ValueTask.FromException<Stream>(new SocketException((int)SocketError.ConnectionRefused))
                : ValueTask.FromResult<Stream>(new MemoryStream());
        }
    }

    private static readonly IReadOnlySet<string> NoHosts = new HashSet<string>();

    /// <summary>
    /// The floor of a core inside compose: its own bridges (the core, Postgres and sandbox networks) and the machine it
    /// runs on, as <c>Meshstead:Egress:FloorFromInterfaces</c> and <c>MESHSTEAD_HOST_ADDRESSES</c> would give it.
    /// </summary>
    private static readonly GuardFloor ComposeFloor = new(
        [(IPAddress.Parse("172.20.0.0"), 16), (IPAddress.Parse("172.22.0.0"), 16), (IPAddress.Parse("172.23.0.0"), 16)],
        new HashSet<IPAddress> { IPAddress.Parse("10.0.0.11") });

    private const string PublicV6 = "2606:2800:220:1:248:1893:25c8:1946";

    [Fact]
    public async Task the_connection_goes_to_the_address_that_was_checked()
    {
        var resolver = new ScriptedResolver().Answer("rebind.example", ["93.184.216.34"], ["10.0.0.5"]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, NoHosts, dial.DialAsync, GuardFloor.None);

        await using var stream = await connector.ConnectAsync("rebind.example", 443, CancellationToken.None);

        dial.Calls.ShouldHaveSingleItem().ShouldBe(new IPEndPoint(IPAddress.Parse("93.184.216.34"), 443));
        resolver.Lookups.ShouldBe(["rebind.example"]);
    }

    [Fact]
    public async Task a_name_with_any_private_address_is_refused()
    {
        var resolver = new ScriptedResolver().Answer("mixed.example", ["93.184.216.34", "10.0.0.5"]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, NoHosts, dial.DialAsync, GuardFloor.None);

        var e = await Should.ThrowAsync<FetchRefusedException>(() => connector.ConnectAsync("mixed.example", 80, CancellationToken.None).AsTask());

        dial.Calls.ShouldBeEmpty();
        e.Message.ShouldContain("mixed.example");
        e.Message.ShouldNotContain("10.0.0.5", Case.Insensitive, "the message must not map the LAN for whoever asked");
    }

    [Theory]
    [InlineData("10.0.0.11")]
    [InlineData("[::1]")]
    [InlineData("::1")]
    [InlineData("localhost")]
    [InlineData("[::ffff:127.0.0.1]")]
    public async Task a_private_literal_is_refused(string host)
    {
        var resolver = new ScriptedResolver().Answer("localhost", ["127.0.0.1", "::1"]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, NoHosts, dial.DialAsync, GuardFloor.None);

        await Should.ThrowAsync<FetchRefusedException>(() => connector.ConnectAsync(host, 80, CancellationToken.None).AsTask());

        dial.Calls.ShouldBeEmpty();
        if (host != "localhost")
            resolver.Lookups.ShouldBeEmpty("an address is checked as it is, not looked up");
    }

    [Fact]
    public async Task an_allowed_host_may_be_on_the_lan()
    {
        var resolver = new ScriptedResolver()
            .Answer("nas.home", ["10.0.0.20"])
            .Answer("other.nas.home", ["10.0.0.21"]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, new HashSet<string> { "nas.home" }, dial.DialAsync, GuardFloor.None);

        await using (await connector.ConnectAsync("NAS.home", 8080, CancellationToken.None)) { }

        dial.Calls.ShouldHaveSingleItem().ShouldBe(new IPEndPoint(IPAddress.Parse("10.0.0.20"), 8080));
        // Exact names only: no wildcards, no subdomains.
        await Should.ThrowAsync<FetchRefusedException>(() => connector.ConnectAsync("other.nas.home", 80, CancellationToken.None).AsTask());
        dial.Calls.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("nas.test")]
    [InlineData("NAS.Test.")]
    [InlineData("xn--bcher-kva.example")]
    [InlineData("BÜCHER.example.")]
    [InlineData("10.0.0.30")]
    public async Task allowed_hosts_match_as_the_connector_sees_them(string host)
    {
        // Entries are written by people; hosts arrive from the handler in ASCII (punycode). Both are normalised alike.
        var resolver = new ScriptedResolver()
            .Answer("nas.test", ["10.0.0.20"]).Answer("nas.test.", ["10.0.0.20"]).Answer("NAS.Test.", ["10.0.0.20"])
            .Answer("xn--bcher-kva.example", ["10.0.0.21"]).Answer("BÜCHER.example.", ["10.0.0.21"]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, new HashSet<string> { "NAS.Test.", "bücher.example", " 10.0.0.30 " }, dial.DialAsync, GuardFloor.None);

        await using (await connector.ConnectAsync(host, 80, CancellationToken.None)) { }

        dial.Calls.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("sub.nas.test")]
    [InlineData("nas.test.evil.example")]
    [InlineData("xn--bcher-kva.example.evil")]
    public async Task an_allowed_host_matches_exactly(string host)
    {
        var resolver = new ScriptedResolver().Answer(host, ["10.0.0.20"]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, new HashSet<string> { "nas.test", "bücher.example", "*.evil.example" }, dial.DialAsync, GuardFloor.None);

        await Should.ThrowAsync<FetchRefusedException>(() => connector.ConnectAsync(host, 80, CancellationToken.None).AsTask());
        dial.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_name_that_resolves_to_nothing_is_refused()
    {
        var resolver = new ScriptedResolver().Answer("empty.example", Array.Empty<string>());
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, NoHosts, dial.DialAsync, GuardFloor.None);

        await Should.ThrowAsync<FetchRefusedException>(() => connector.ConnectAsync("empty.example", 80, CancellationToken.None).AsTask());
        dial.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_real_listener_on_loopback_gets_no_connection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var resolver = new ScriptedResolver().Answer("evil.example", ["127.0.0.1"]);
        var connector = new GuardedConnector(resolver, NoHosts, GuardedConnector.DialAsync, GuardFloor.None);

        await Should.ThrowAsync<FetchRefusedException>(() => connector.ConnectAsync("evil.example", port, CancellationToken.None).AsTask());

        // A connect that got through would be waiting in the listener's backlog by now.
        await Task.Delay(100);
        listener.Pending().ShouldBeFalse();
    }

    // The floor (egress §2, plan Task 1). An admin's allowed host used to skip the address check; most rows below list
    // the host, so only the floor stands between it and the address. Each of those was red on the connector before it.

    private static async Task<FetchRefusedException> RefusedAsync(GuardedConnector connector, string host, int port = 80) =>
        await Should.ThrowAsync<FetchRefusedException>(() => connector.ConnectAsync(host, port, CancellationToken.None).AsTask());

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.2")]
    [InlineData("127.255.255.254")]  // the far end of 127/8
    [InlineData("::1")]
    [InlineData("0.0.0.0")]
    [InlineData("0.1.2.3")]          // inside 0/8, not only 0.0.0.0
    [InlineData("::")]
    public async Task a_listed_host_is_refused_when_it_resolves_to_loopback(string address)
    {
        var resolver = new ScriptedResolver().Answer("nas.test", [address]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, new HashSet<string> { "nas.test" }, dial.DialAsync, GuardFloor.None);

        var e = await RefusedAsync(connector, "nas.test");

        e.Reason.ShouldBe(FetchRefusal.Local);
        e.Message.ShouldBe("nas.test is on the local network or is a special address, so web_fetch won't connect to it.");
        dial.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("postgres", "172.22.0.3")]
    [InlineData("core", "172.20.0.2")]
    [InlineData("sandbox", "172.23.0.2")]
    [InlineData("gateway.test", "172.20.0.1")]
    public async Task a_listed_host_is_refused_when_it_resolves_to_a_core_subnet(string host, string address)
    {
        // A compose service's name, listed by an admin, resolves to an address on one of the core's own bridges.
        var resolver = new ScriptedResolver().Answer(host, [address]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, new HashSet<string> { host }, dial.DialAsync, ComposeFloor);

        (await RefusedAsync(connector, host, 5432)).Reason.ShouldBe(FetchRefusal.Local);
        dial.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("10.0.0.50", "127.0.0.1")]
    [InlineData("93.184.216.34", "172.22.0.3")]
    [InlineData("10.0.0.50", "169.254.169.254")]
    public async Task a_listed_host_is_refused_when_it_resolves_to_a_mixed_answer(string fine, string floored)
    {
        // The floored address comes second, so a check of the first answer alone would let the name through.
        var resolver = new ScriptedResolver().Answer("nas.test", [fine, floored]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, new HashSet<string> { "nas.test" }, dial.DialAsync, ComposeFloor);

        (await RefusedAsync(connector, "nas.test")).Reason.ShouldBe(FetchRefusal.Local);
        dial.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("169.254.1.1")]
    [InlineData("fe80::1")]
    [InlineData("fe80::1%2")]
    [InlineData("fec0::1")]  // the old site-local
    public async Task a_listed_host_is_refused_when_it_resolves_to_link_local(string address)
    {
        var resolver = new ScriptedResolver().Answer("nas.test", [address]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, new HashSet<string> { "nas.test" }, dial.DialAsync, GuardFloor.None);

        (await RefusedAsync(connector, "nas.test")).Reason.ShouldBe(FetchRefusal.Local);
        dial.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("224.0.0.1")]
    [InlineData("239.255.255.250")]
    [InlineData("255.255.255.255")]
    [InlineData("240.0.0.1")]
    [InlineData("ff02::1")]
    [InlineData("ff05::1")]          // multicast beyond the link
    [InlineData("fd12:3456::20%3")]  // a zone has meaning only on one link
    public async Task a_listed_host_is_refused_when_it_resolves_to_multicast_broadcast_or_a_zone(string address)
    {
        var resolver = new ScriptedResolver().Answer("nas.test", [address]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, new HashSet<string> { "nas.test" }, dial.DialAsync, GuardFloor.None);

        (await RefusedAsync(connector, "nas.test")).Reason.ShouldBe(FetchRefusal.Local);
        dial.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("169.254.169.254")]  // most clouds
    [InlineData("100.100.100.200")]  // Alibaba Cloud, inside carrier NAT
    [InlineData("fd00:ec2::254")]    // AWS over IPv6
    [InlineData("fd00:ec2::23")]     // EKS Pod Identity Agent over IPv6: IAM credentials
    [InlineData("fd20:ce::254")]     // Google Cloud over IPv6
    [InlineData("fd00:c1::a9fe:a9fe")] // Oracle Cloud over IPv6
    [InlineData("168.63.129.16")]    // Azure's WireServer, a public-looking address
    [InlineData("192.0.0.192")]      // Oracle Cloud Classic, in 192.0.0.0/24
    [InlineData("192.0.0.8")]        // elsewhere in 192.0.0.0/24, the protocol assignments
    public async Task a_listed_host_is_refused_when_it_resolves_to_a_cloud_metadata_address(string address)
    {
        var resolver = new ScriptedResolver().Answer("nas.test", [address]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, new HashSet<string> { "nas.test" }, dial.DialAsync, GuardFloor.None);

        (await RefusedAsync(connector, "nas.test")).Reason.ShouldBe(FetchRefusal.Local);
        dial.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("10.0.0.50")]
    [InlineData("192.168.1.20")]
    [InlineData("100.64.0.7")]  // carrier NAT, as a tailnet address
    [InlineData("fd12:3456::20")]
    public async Task a_listed_lan_host_still_connects(string address)
    {
        // The control for the rows above: the same connector and floor, and a LAN address an admin may list.
        var resolver = new ScriptedResolver().Answer("nas.test", [address]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, new HashSet<string> { "nas.test" }, dial.DialAsync, ComposeFloor);

        await using (await connector.ConnectAsync("nas.test", 5000, CancellationToken.None)) { }

        dial.Calls.ShouldHaveSingleItem().ShouldBe(new IPEndPoint(IPAddress.Parse(address), 5000));
    }

    [Theory]
    [InlineData("2130706433")]   // decimal
    [InlineData("0x7f.1")]       // hex, two parts
    [InlineData("0x7f000001")]   // hex
    [InlineData("0177.0.0.1")]   // octal
    [InlineData("127.1")]        // two parts
    [InlineData("0")]            // 0.0.0.0
    [InlineData("[::1]")]
    [InlineData("[::ffff:127.0.0.1]")]
    [InlineData("[::ffff:7f00:1]")]
    [InlineData("[::ffff:169.254.169.254]")]
    public async Task a_listed_literal_in_a_special_range_is_refused_without_a_lookup(string host)
    {
        // The resolver knows NO name at all. Were any of these read as a name and not an address, the lookup would
        // throw "not found" and the row would fail with a SocketException, not the floor's refusal: so each row also
        // shows that .NET reads it as an address. The literal is itself the listed host.
        var resolver = new ScriptedResolver();
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, new HashSet<string> { host }, dial.DialAsync, GuardFloor.None);

        (await RefusedAsync(connector, host)).Reason.ShouldBe(FetchRefusal.Local);
        resolver.Lookups.ShouldBeEmpty();
        dial.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_listed_host_address_is_refused_even_when_public()
    {
        var floor = new GuardFloor([], new HashSet<IPAddress> { IPAddress.Parse("93.184.216.40") });
        var resolver = new ScriptedResolver()
            .Answer("home.test", ["93.184.216.40"])
            .Answer("listed.test", ["93.184.216.40"])
            .Answer("other.test", ["93.184.216.34"]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, new HashSet<string> { "listed.test" }, dial.DialAsync, floor);

        // The machine Meshstead runs on, by its public address: by a name, by a listed name, and as literals.
        (await RefusedAsync(connector, "home.test", 443)).Reason.ShouldBe(FetchRefusal.Local);
        (await RefusedAsync(connector, "listed.test", 443)).Reason.ShouldBe(FetchRefusal.Local);
        (await RefusedAsync(connector, "93.184.216.40", 443)).Reason.ShouldBe(FetchRefusal.Local);
        (await RefusedAsync(connector, "[::ffff:93.184.216.40]", 443)).Reason.ShouldBe(FetchRefusal.Local);
        dial.Calls.ShouldBeEmpty();

        // Control: another public address connects through the same connector.
        await using (await connector.ConnectAsync("other.test", 443, CancellationToken.None)) { }
        dial.Calls.ShouldHaveSingleItem().ShouldBe(new IPEndPoint(IPAddress.Parse("93.184.216.34"), 443));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task an_ipv4_only_connector_refuses_a_name_with_only_ipv6_answers(bool ipv4Only)
    {
        var resolver = new ScriptedResolver().Answer("v6.test", [PublicV6]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, NoHosts, dial.DialAsync, GuardFloor.None, ipv4Only);

        if (ipv4Only)
        {
            var e = await RefusedAsync(connector, "v6.test", 443);
            e.Reason.ShouldBe(FetchRefusal.IPv6);
            e.Message.ShouldNotContain(PublicV6, Case.Insensitive);
            dial.Calls.ShouldBeEmpty();
        }
        else
        {
            // Control: without the option the public IPv6 answer is dialled, as before.
            await using (await connector.ConnectAsync("v6.test", 443, CancellationToken.None)) { }
            dial.Calls.ShouldHaveSingleItem().ShouldBe(new IPEndPoint(IPAddress.Parse(PublicV6), 443));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task an_ipv4_only_connector_refuses_an_ipv6_literal(bool ipv4Only)
    {
        var resolver = new ScriptedResolver();
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, NoHosts, dial.DialAsync, GuardFloor.None, ipv4Only);

        if (ipv4Only)
        {
            (await RefusedAsync(connector, $"[{PublicV6}]", 443)).Reason.ShouldBe(FetchRefusal.IPv6);
            dial.Calls.ShouldBeEmpty();
        }
        else
        {
            await using (await connector.ConnectAsync($"[{PublicV6}]", 443, CancellationToken.None)) { }
            dial.Calls.ShouldHaveSingleItem();
        }
        resolver.Lookups.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task an_ipv4_only_connector_dials_only_the_ipv4_answer_of_a_mixed_public_name(bool ipv4Only)
    {
        // Every dial fails, so the connector tries each address it would ever dial, and the list shows them all.
        var resolver = new ScriptedResolver().Answer("both.test", [PublicV6, "93.184.216.34"]);
        var dial = new RecordingDial { Refuse = true };
        var connector = new GuardedConnector(resolver, NoHosts, dial.DialAsync, GuardFloor.None, ipv4Only);

        await Should.ThrowAsync<SocketException>(() => connector.ConnectAsync("both.test", 443, CancellationToken.None).AsTask());

        IPEndPoint v4 = new(IPAddress.Parse("93.184.216.34"), 443), v6 = new(IPAddress.Parse(PublicV6), 443);
        // Control (false): the order before the option, every answer as it came.
        dial.Calls.ShouldBe(ipv4Only ? new[] { v4 } : new[] { v6, v4 });
    }

    [Theory]
    // The host asked for and its port; what the host answers now (a literal answers itself); the listed destination's host and its
    // pinned addresses (both on port 8123); the address dialled, or none when it is refused (floor: refused by the floor, which no
    // reconnect mends).
    [InlineData("ha.lan", 8123, "192.168.1.40", "ha.lan", "192.168.1.40", "192.168.1.40:8123")]   // the control
    [InlineData("HA.Lan.", 8123, "192.168.1.40", "ha.lan", "192.168.1.40", "192.168.1.40:8123")]  // the same host, spelled otherwise
    [InlineData("192.168.1.40", 8123, "", "192.168.1.40", "192.168.1.40", "192.168.1.40:8123")]   // a literal, pinned to itself
    [InlineData("192.168.1.40.", 8123, "", "192.168.1.40", "192.168.1.40", "192.168.1.40:8123")]  // the literal with a trailing dot
    [InlineData("ha.lan", 8124, "192.168.1.40", "ha.lan", "192.168.1.40", "")]                    // another port of the host
    [InlineData("nas.lan", 8123, "192.168.1.40", "ha.lan", "192.168.1.40", "")]                   // another host, at the pinned address
    [InlineData("ha.lan", 8123, "192.168.1.42", "ha.lan", "192.168.1.40", "")]                    // the name answers another address now
    [InlineData("ha.lan", 8123, "192.168.1.40,192.168.1.42", "ha.lan", "192.168.1.40", "")]       // and one more, outside the pin
    [InlineData("[::ffff:192.168.1.40]", 8123, "", "192.168.1.40", "192.168.1.40", "")]           // the literal as a mapped IPv6 one
    [InlineData("ha.lan", 8123, "127.0.0.1", "ha.lan", "127.0.0.1", "floor")]                     // pinned to loopback: the floor's
    [InlineData("ha.lan", 8123, "10.0.0.11", "ha.lan", "10.0.0.11", "floor")]                     // pinned to the machine Meshstead runs on
    [InlineData("ha.lan", 8123, "172.22.0.3", "ha.lan", "172.22.0.3", "floor")]                   // pinned into the core's own subnet
    public async Task a_listed_destination_connects_only_at_its_own_host_and_port_and_its_pinned_addresses(string host, int port, string answers,
        string destination, string pins, string dialled)
    {
        var resolver = new ScriptedResolver();
        if (answers.Length > 0) resolver.Answer(GuardedConnector.NormaliseHost(host)!, answers.Split(','));
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, NoHosts, dial.DialAsync, ComposeFloor);
        var allowed = new ApprovedDestination(destination, 8123, [.. pins.Split(',').Select(IPAddress.Parse)]);

        var connecting = connector.ConnectListedAsync(host, port, allowed, CancellationToken.None).AsTask();

        if (dialled is "" or "floor")
        {
            var e = await Should.ThrowAsync<FetchRefusedException>(connecting);
            e.Reason.ShouldBe(FetchRefusal.Local);
            e.Floor.ShouldBe(dialled == "floor");
            dial.Calls.ShouldBeEmpty();
            return;
        }
        await using var stream = await connecting;
        dial.Calls.Select(c => c.ToString()).ShouldBe([dialled]);
    }

    [Fact]
    public void the_floor_reads_an_ipv4_mapped_address_as_ipv4()
    {
        var floor = new GuardFloor(
            [(IPAddress.Parse("172.22.0.0"), 16)],
            new HashSet<IPAddress> { IPAddress.Parse("93.184.216.40"), IPAddress.Parse("::ffff:93.184.216.41") });

        floor.Refuses(IPAddress.Parse("::ffff:127.0.0.1")).ShouldBeTrue();
        floor.Refuses(IPAddress.Parse("::ffff:169.254.169.254")).ShouldBeTrue();
        floor.Refuses(IPAddress.Parse("::ffff:172.22.0.3")).ShouldBeTrue("in a subnet of the floor");
        floor.Refuses(IPAddress.Parse("::ffff:93.184.216.40")).ShouldBeTrue("a host address, given as IPv4");
        floor.Refuses(IPAddress.Parse("93.184.216.41")).ShouldBeTrue("a host address, given mapped");
        // Controls: the same forms of addresses outside the floor.
        floor.Refuses(IPAddress.Parse("::ffff:93.184.216.34")).ShouldBeFalse();
        floor.Refuses(IPAddress.Parse("93.184.216.34")).ShouldBeFalse();
        floor.Refuses(IPAddress.Parse("::ffff:172.23.0.3")).ShouldBeFalse();
    }

    [Theory]
    [InlineData("postgres", FetchRefusal.Local)]
    [InlineData("core", FetchRefusal.Local)]
    [InlineData("sandbox", FetchRefusal.Local)]
    [InlineData("localhost", FetchRefusal.Local)]
    [InlineData("localhost.", FetchRefusal.Local)]
    [InlineData("nas.lan", FetchRefusal.Local)]
    [InlineData("cgnat.test", FetchRefusal.Local)]
    [InlineData("127.0.0.1", FetchRefusal.Local)]
    [InlineData("[::1]", FetchRefusal.Local)]
    [InlineData("0.0.0.0", FetchRefusal.Local)]
    [InlineData("[::ffff:127.0.0.1]", FetchRefusal.Local)]
    [InlineData("169.254.169.254", FetchRefusal.Local)]
    [InlineData("172.20.0.1", FetchRefusal.Local)]
    [InlineData("10.0.0.11", FetchRefusal.Local)]
    [InlineData("100.64.0.7", FetchRefusal.Local)]
    [InlineData("2130706433", FetchRefusal.Local)]
    [InlineData("0x7f.1", FetchRefusal.Local)]
    [InlineData("[" + PublicV6 + "]", FetchRefusal.IPv6)]
    public async Task the_egress_gates_connector_reaches_no_internal_target(string host, FetchRefusal reason)
    {
        // The connector the core's egress gate builds (plan Task 3): nothing listed, IPv4 only, the compose floor. The
        // gate-level row, a_networked_run_cannot_reach_internal_targets_through_the_proxy, is Task 3's, through the
        // preamble; this is its connector half. The resolver knows only the names seeded here: "2130706433" and
        // "0x7f.1" are NOT seeded, so they are refused with no lookup only because .NET reads them as addresses.
        var resolver = new ScriptedResolver()
            .Answer("postgres", ["172.22.0.3"]).Answer("core", ["172.20.0.2"]).Answer("sandbox", ["172.23.0.2"])
            .Answer("localhost", ["127.0.0.1", "::1"]).Answer("localhost.", ["127.0.0.1", "::1"])
            .Answer("nas.lan", ["10.0.0.50"]).Answer("cgnat.test", ["100.64.0.7"]).Answer("pypi.test", ["93.184.216.34"]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, NoHosts, dial.DialAsync, ComposeFloor, ipv4Only: true);

        (await RefusedAsync(connector, host, 443)).Reason.ShouldBe(reason);
        dial.Calls.ShouldBeEmpty();
        var name = host.TrimStart('[').TrimEnd(']');
        resolver.Lookups.ShouldBe(IPAddress.TryParse(name, out _) ? Array.Empty<string>() : new[] { name });

        // Control: a public name connects through the same connector.
        await using (await connector.ConnectAsync("pypi.test", 443, CancellationToken.None)) { }
        dial.Calls.ShouldHaveSingleItem().ShouldBe(new IPEndPoint(IPAddress.Parse("93.184.216.34"), 443));
    }

    [Fact]
    public void the_subnet_floor_is_off_unless_asked_for()
    {
        // On bare metal the core's own interfaces include the LAN: reading them would make every LAN host "the core's
        // own subnet". So they are read only when Meshstead:Egress:FloorFromInterfaces says so (compose does).
        var own = ThisMachine.RequireLanAddress();

        var off = GuardFloor.FromSettings(Settings());
        var on = GuardFloor.FromSettings(Settings(("FloorFromInterfaces", "true")));

        off.Subnets.ShouldBeEmpty();
        off.HostAddresses.ShouldBeEmpty();
        off.Refuses(own).ShouldBeFalse();
        on.Refuses(own).ShouldBeTrue();
    }

    [Fact]
    public void host_addresses_are_read_from_one_comma_separated_setting()
    {
        var floor = GuardFloor.FromSettings(Settings(("HostAddresses", " 10.0.0.11 , 203.0.113.5,2001:db8::11, ::ffff:10.0.0.12,fd12::11 ")));

        floor.HostAddresses.ShouldBe(
            new[]
            {
                IPAddress.Parse("10.0.0.11"), IPAddress.Parse("203.0.113.5"), IPAddress.Parse("2001:db8::11"),
                IPAddress.Parse("10.0.0.12"), IPAddress.Parse("fd12::11"),
            }, ignoreOrder: true);
        GuardFloor.FromSettings(Settings(("HostAddresses", " , "))).HostAddresses.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("10.0.0")]       // .NET reads it as 10.0.0.0
    [InlineData("010.0.0.11")]   // .NET reads it as 8.0.0.11
    [InlineData("nas.lan")]
    [InlineData("10.0.0.0/24")]
    public void a_host_address_that_is_not_one_plain_address_stops_the_floor(string entry)
    {
        // An entry the floor would read as some other address, or not at all, is refused, not dropped: dropped, the
        // machine it was meant to protect would be reachable with no one told.
        var e = Should.Throw<InvalidOperationException>(() => GuardFloor.FromSettings(Settings(("HostAddresses", $"10.0.0.12,{entry}"))));

        e.Message.ShouldBe("Meshstead:Egress:HostAddresses must list IP addresses separated by commas, such as 192.168.1.50; entry 2 isn't one.");
    }

    [Theory]
    [InlineData("::10.0.0.11")]       // IPv4-compatible: names an address nothing dials, not 10.0.0.11
    [InlineData("64:ff9b::a00:b")]    // NAT64 for 10.0.0.11
    [InlineData("::ffff:0:a00:b")]    // IPv4-translated, for 10.0.0.11
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("fe80::1")]
    [InlineData("fe80::1%1")]         // a zone
    [InlineData("fd00:ec2::254")]     // a metadata address
    public void a_host_address_the_floor_never_dials_anyway_stops_the_floor(string entry)
    {
        // Such an entry protects nothing (the floor refuses it already), and the IPv4 address it seems to name would
        // stay reachable with no one told. The controls are host_addresses_are_read_from_one_comma_separated_setting's
        // mapped and unique-local entries, which are kept.
        var e = Should.Throw<InvalidOperationException>(() => GuardFloor.FromSettings(Settings(("HostAddresses", $"10.0.0.12,{entry}"))));

        e.Message.ShouldBe("Meshstead:Egress:HostAddresses entry 2 is an IPv6 address that is never connected to anyway, so it protects nothing; list the address the machine is reached on, such as 192.168.1.50.");
    }

    [Theory]
    [InlineData("64:ff9b::a00:b")]           // NAT64 for 10.0.0.11, the host's own address
    [InlineData("64:ff9b::7f00:1")]          // NAT64 for 127.0.0.1
    [InlineData("64:ff9b:1::7f00:1")]        // local-use NAT64
    [InlineData("2002:7f00:1::1")]           // 6to4 for 127.0.0.1
    [InlineData("2002:a9fe:a9fe::1")]        // 6to4 for 169.254.169.254
    [InlineData("2001:0:4136:e378:8000:63bf:80ff:fffe")] // Teredo
    [InlineData("::ffff:0:7f00:1")]          // IPv4-translated, for 127.0.0.1
    [InlineData("::7f00:1")]                 // IPv4-compatible, for 127.0.0.1
    [InlineData("100::1")]                   // discard
    public async Task a_listed_host_is_refused_when_it_resolves_to_an_ipv6_form_that_carries_an_ipv4_address(string address)
    {
        // Each of these can reach an IPv4 address through a translator or a tunnel, the floor's own included. Only
        // global unicast and unique-local IPv6 are dialled.
        var resolver = new ScriptedResolver().Answer("nas.test", [address]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, new HashSet<string> { "nas.test" }, dial.DialAsync, ComposeFloor);

        (await RefusedAsync(connector, "nas.test")).Reason.ShouldBe(FetchRefusal.Local);
        dial.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(PublicV6)]
    [InlineData("2001:4860::8888")]   // inside 2001::/16, outside Teredo's 2001::/32
    [InlineData("2001:db8::1")]       // documentation: like IPv4's TEST-NETs, it reaches nothing
    [InlineData("3fff::1")]           // the newer documentation range
    [InlineData("fc00::1")]           // the low end of unique-local
    [InlineData("fd00:ec2::253")]     // AWS's DNS, beside its metadata: unique-local stays listable
    [InlineData("fd00:ec2::22")]      // beside the Pod Identity Agent
    [InlineData("fd00:c1::a9fe:a9ff")] // beside Oracle's metadata
    public async Task a_listed_host_on_a_global_or_unique_local_ipv6_address_still_connects(string address)
    {
        // The control for the IPv6 rows above: the same connector and floor.
        var resolver = new ScriptedResolver().Answer("nas.test", [address]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, new HashSet<string> { "nas.test" }, dial.DialAsync, ComposeFloor);

        await using (await connector.ConnectAsync("nas.test", 443, CancellationToken.None)) { }

        dial.Calls.ShouldHaveSingleItem().ShouldBe(new IPEndPoint(IPAddress.Parse(address), 443));
    }

    [Theory]
    [InlineData("192.168.16.0", 20, "192.168.15.255", false)]
    [InlineData("192.168.16.0", 20, "192.168.16.0", true)]
    [InlineData("192.168.16.0", 20, "192.168.31.255", true)]
    [InlineData("192.168.16.0", 20, "192.168.32.0", false)]
    [InlineData("172.16.0.0", 12, "172.15.255.255", false)]
    [InlineData("172.16.0.0", 12, "172.31.255.255", true)]
    [InlineData("172.16.0.0", 12, "172.32.0.0", false)]
    [InlineData("10.1.2.128", 25, "10.1.2.127", false)]
    [InlineData("10.1.2.128", 25, "10.1.2.200", true)]
    [InlineData("10.1.2.3", 32, "10.1.2.3", true)]
    [InlineData("10.1.2.3", 32, "10.1.2.4", false)]
    [InlineData("fd12:3456:8000::", 33, "fd12:3456:8000::1", true)]
    [InlineData("fd12:3456:8000::", 33, "fd12:3456:7fff::1", false)]
    public void the_floor_matches_a_subnet_whose_prefix_is_not_whole_bytes(string network, int prefix, string address, bool refused)
    {
        // Docker's default pools hand out /20s once 172.17-31 are used; a bridge may have any prefix.
        var floor = new GuardFloor([(IPAddress.Parse(network), prefix)], new HashSet<IPAddress>());

        floor.Refuses(IPAddress.Parse(address)).ShouldBe(refused);
    }

    [Fact]
    public void a_bad_host_address_fails_the_hosts_start_up_check()
    {
        // Every tool depends on the floor through web_fetch, so a bad entry must stop the boot, not a tool call.
        var config = Settings(("HostAddresses", "10.0.0.11,nas.lan"));
        using var provider = new ServiceCollection()
            .AddSingleton(config)
            .AddMeshsteadTools(config)
            .BuildServiceProvider();

        var e = Should.Throw<OptionsValidationException>(
            () => provider.GetRequiredService<IStartupValidator>().Validate());

        e.Message.ShouldBe("Meshstead:Egress:HostAddresses must list IP addresses separated by commas, such as 192.168.1.50; entry 2 isn't one.");
    }

    [Fact]
    public void a_good_host_address_passes_the_hosts_start_up_check()
    {
        var config = Settings(("HostAddresses", "10.0.0.11, 203.0.113.5"));
        using var provider = new ServiceCollection()
            .AddSingleton(config)
            .AddMeshsteadTools(config)
            .BuildServiceProvider();

        provider.GetRequiredService<IStartupValidator>().Validate();
        provider.GetRequiredService<GuardFloor>().HostAddresses.Count.ShouldBe(2);
    }

    private static IConfiguration Settings(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(s => $"{GuardFloor.Section}:{s.Key}", s => (string?)s.Value))
            .Build();
}
