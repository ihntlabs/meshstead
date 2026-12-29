using System.Net;
using System.Net.Sockets;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Network;

public class AdminGuardedConnectorTests
{
    private sealed class StubResolver(Func<string, IPAddress[]> resolve) : IHostResolver
    {
        public int Calls { get; private set; }
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(resolve(host));
        }
    }

    private sealed class RecordingDial
    {
        public List<IPEndPoint> Targets { get; } = [];
        public Func<IPEndPoint, ValueTask<Stream>>? Handler { get; set; }

        public ValueTask<Stream> DialAsync(IPEndPoint ep, CancellationToken ct)
        {
            Targets.Add(ep);
            return Handler is not null ? Handler(ep) : ValueTask.FromResult<Stream>(new MemoryStream());
        }
    }

    [Theory]
    [InlineData("localhost", "127.0.0.1", false)]
    [InlineData("localhost", "::1", false)]
    [InlineData("127.0.0.1", "127.0.0.1", false)]
    [InlineData("[::1]", "::1", false)]
    [InlineData("::ffff:127.0.0.1", "127.0.0.1", false)]
    [InlineData("127.0.0.1.", "127.0.0.1", false)]
    public async Task explicit_loopback_hosts_are_allowed_when_not_in_floor_subnets(string host, string resolvedIp, bool isHttps)
    {
        var resolver = new StubResolver(_ => [IPAddress.Parse(resolvedIp)]);
        var dial = new RecordingDial();
        var connector = new AdminGuardedConnector(resolver, GuardFloor.None, dial.DialAsync);

        await using var stream = await connector.ConnectAsync(host, 11434, isHttps, CancellationToken.None);

        dial.Targets.ShouldHaveSingleItem().Address.ShouldBe(IPAddress.Parse(resolvedIp));
        dial.Targets[0].Port.ShouldBe(11434);
    }

    [Fact]
    public async Task explicit_loopback_host_is_refused_if_in_floor_subnets()
    {
        var floor = new GuardFloor([(IPAddress.Parse("127.0.0.0"), 8)], new HashSet<IPAddress>());
        var resolver = new StubResolver(_ => [IPAddress.Parse("127.0.0.1")]);
        var dial = new RecordingDial();
        var connector = new AdminGuardedConnector(resolver, floor, dial.DialAsync);

        var ex = await Should.ThrowAsync<FetchRefusedException>(
            async () => await connector.ConnectAsync("localhost", 11434, isHttps: false, CancellationToken.None));

        ex.Reason.ShouldBe(FetchRefusal.Local);
        ex.Floor.ShouldBeTrue();
        dial.Targets.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("169.254.169.254")]
    [InlineData("93.184.216.34")]
    [InlineData("::ffff:169.254.169.254")]
    public async Task poisoned_localhost_resolving_outside_loopback_is_refused_without_leaking_ip(string poisonedIp)
    {
        var resolver = new StubResolver(_ => [IPAddress.Loopback, IPAddress.Parse(poisonedIp)]);
        var dial = new RecordingDial();
        var connector = new AdminGuardedConnector(resolver, GuardFloor.None, dial.DialAsync);

        var ex = await Should.ThrowAsync<FetchRefusedException>(
            async () => await connector.ConnectAsync("localhost", 11434, isHttps: false, CancellationToken.None));

        ex.Reason.ShouldBe(FetchRefusal.Local);
        ex.Floor.ShouldBeTrue();
        ex.Message.ShouldNotContain(poisonedIp);
        dial.Targets.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("host.docker.internal", "192.168.65.254")]
    [InlineData("host.containers.internal", "10.88.0.1")]
    [InlineData("host.docker.internal", "127.0.0.1")]
    [InlineData("host.containers.internal", "::1")]
    public async Task container_host_gateway_allows_non_special_and_loopback_addresses(string host, string resolvedIp)
    {
        var resolver = new StubResolver(_ => [IPAddress.Parse(resolvedIp)]);
        var dial = new RecordingDial();
        var connector = new AdminGuardedConnector(resolver, GuardFloor.None, dial.DialAsync);

        await using var stream = await connector.ConnectAsync(host, 8080, isHttps: false, CancellationToken.None);

        dial.Targets.ShouldHaveSingleItem().Address.ShouldBe(IPAddress.Parse(resolvedIp));
    }

    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("169.254.1.2")]
    [InlineData("100.100.100.200")]
    [InlineData("168.63.129.16")]
    [InlineData("192.0.0.192")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("240.0.0.1")]
    [InlineData("fe80::1")]
    [InlineData("ff02::1")]
    [InlineData("::")]
    [InlineData("fd00:ec2::254")]
    [InlineData("fd00:ec2::23")]
    [InlineData("fd20:ce::254")]
    [InlineData("fd00:c1::a9fe:a9fe")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("::ffff:0.0.0.0")]
    [InlineData("::ffff:224.0.0.1")]
    public async Task container_host_gateway_refuses_metadata_link_local_multicast_unspecified_and_reserved(string badIp)
    {
        var resolver = new StubResolver(_ => [IPAddress.Parse(badIp)]);
        var dial = new RecordingDial();
        var connector = new AdminGuardedConnector(resolver, GuardFloor.None, dial.DialAsync);

        var ex = await Should.ThrowAsync<FetchRefusedException>(
            async () => await connector.ConnectAsync("host.docker.internal", 11434, isHttps: false, CancellationToken.None));

        ex.Reason.ShouldBe(FetchRefusal.Local);
        ex.Floor.ShouldBeTrue();
        ex.Message.ShouldNotContain(badIp);
        dial.Targets.ShouldBeEmpty();
    }

    [Fact]
    public async Task container_host_gateway_refuses_floor_subnet()
    {
        var floor = new GuardFloor([(IPAddress.Parse("172.18.0.0"), 16)], new HashSet<IPAddress>());
        var resolver = new StubResolver(_ => [IPAddress.Parse("172.18.0.1")]);
        var dial = new RecordingDial();
        var connector = new AdminGuardedConnector(resolver, floor, dial.DialAsync);

        var ex = await Should.ThrowAsync<FetchRefusedException>(
            async () => await connector.ConnectAsync("host.containers.internal", 8080, isHttps: false, CancellationToken.None));

        ex.Reason.ShouldBe(FetchRefusal.Local);
        ex.Floor.ShouldBeTrue();
        dial.Targets.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("metadata.google.internal")]
    [InlineData("sub.metadata.google.internal")]
    [InlineData("metadata.goog")]
    [InlineData("metadata.azure.com")]
    [InlineData("instance-data")]
    [InlineData("metadata")]
    [InlineData("metadata.google.internal.")]
    public async Task blocked_metadata_hostnames_are_refused_without_dns_lookup(string host)
    {
        var resolver = new StubResolver(_ => [IPAddress.Parse("93.184.216.34")]);
        var dial = new RecordingDial();
        var connector = new AdminGuardedConnector(resolver, GuardFloor.None, dial.DialAsync);

        var ex = await Should.ThrowAsync<FetchRefusedException>(
            async () => await connector.ConnectAsync(host, 80, isHttps: false, CancellationToken.None));

        ex.Reason.ShouldBe(FetchRefusal.Local);
        ex.Floor.ShouldBeTrue();
        resolver.Calls.ShouldBe(0);
        dial.Targets.ShouldBeEmpty();
    }

    [Fact]
    public async Task regular_hosts_allow_lan_and_public_https_and_block_rebinding_and_public_http()
    {
        var floor = new GuardFloor([(IPAddress.Parse("172.20.0.0"), 16)], new HashSet<IPAddress> { IPAddress.Parse("198.51.100.5") });
        var dial = new RecordingDial();
        var resolver = new StubResolver(host => host switch
        {
            "searxng" => [IPAddress.Parse("192.168.10.20")],
            "api.search.brave.com" => [IPAddress.Parse("93.184.216.34")],
            "rebind-loopback.example" => [IPAddress.Loopback],
            "rebind-metadata.example" => [IPAddress.Parse("169.254.169.254")],
            "rebind-floor.example" => [IPAddress.Parse("172.20.1.9")],
            "rebind-self.example" => [IPAddress.Parse("198.51.100.5")],
            "rebind-mapped.example" => [IPAddress.Parse("::ffff:169.254.169.254")],
            "mixed.example" => [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("10.0.0.2")],
            _ => [],
        });

        var connector = new AdminGuardedConnector(resolver, floor, dial.DialAsync);

        // LAN HTTP (e.g. Docker Compose searxng:8080) allowed
        await using (await connector.ConnectAsync("searxng", 8080, isHttps: false, CancellationToken.None)) { }
        dial.Targets.Last().Address.ShouldBe(IPAddress.Parse("192.168.10.20"));

        // Public HTTPS allowed
        await using (await connector.ConnectAsync("api.search.brave.com", 443, isHttps: true, CancellationToken.None)) { }
        dial.Targets.Last().Address.ShouldBe(IPAddress.Parse("93.184.216.34"));

        // Public plain HTTP refused
        var httpEx = await Should.ThrowAsync<FetchRefusedException>(
            async () => await connector.ConnectAsync("api.search.brave.com", 80, isHttps: false, CancellationToken.None));
        httpEx.Reason.ShouldBe(FetchRefusal.Local);
        httpEx.Floor.ShouldBeTrue();

        foreach (var bad in new[] { "rebind-loopback.example", "rebind-metadata.example", "rebind-floor.example", "rebind-self.example", "rebind-mapped.example", "mixed.example" })
        {
            var ex = await Should.ThrowAsync<FetchRefusedException>(
                async () => await connector.ConnectAsync(bad, 443, isHttps: true, CancellationToken.None));
            ex.Reason.ShouldBe(FetchRefusal.Local);
            ex.Floor.ShouldBeTrue();
        }

        // Empty DNS answer throws NoAddress
        var emptyEx = await Should.ThrowAsync<FetchRefusedException>(
            async () => await connector.ConnectAsync("missing.example", 443, isHttps: true, CancellationToken.None));
        emptyEx.Reason.ShouldBe(FetchRefusal.NoAddress);
    }

    [Fact]
    public async Task connector_resolves_once_and_falls_back_to_next_checked_address_on_dial_error()
    {
        var first = IPAddress.Parse("192.168.1.10");
        var second = IPAddress.Parse("192.168.1.11");
        var resolver = new StubResolver(_ => [first, second]);
        var dial = new RecordingDial
        {
            Handler = ep => ep.Address.Equals(first)
                ? ValueTask.FromException<Stream>(new SocketException((int)SocketError.ConnectionRefused))
                : ValueTask.FromResult<Stream>(new MemoryStream()),
        };
        var connector = new AdminGuardedConnector(resolver, GuardFloor.None, dial.DialAsync);

        await using var stream = await connector.ConnectAsync("searxng.local", 8080, isHttps: false, CancellationToken.None);

        resolver.Calls.ShouldBe(1);
        dial.Targets.Select(t => t.Address).ShouldBe([first, second]);
    }

    [Fact]
    public void transports_configure_hardened_handlers_with_live_connect_callback()
    {
        var resolver = new StubResolver(_ => [IPAddress.Loopback]);

        using var search = new SearchTransport(resolver, GuardFloor.None);
        AssertHardenedHandler(search.Handler, TimeSpan.FromSeconds(10));

        using var imageGen = new GuardedImageGenTransport(resolver, GuardFloor.None);
        AssertHardenedHandler(imageGen.Handler, TimeSpan.FromSeconds(10));

        using var decision = new GuardedDecisionTransport(resolver, GuardFloor.None);
        AssertHardenedHandler(decision.Handler, TimeSpan.FromSeconds(5));
    }

    private static void AssertHardenedHandler(SocketsHttpHandler handler, TimeSpan expectedTimeout)
    {
        handler.AllowAutoRedirect.ShouldBeFalse();
        handler.UseCookies.ShouldBeFalse();
        handler.UseProxy.ShouldBeFalse();
        handler.PreAuthenticate.ShouldBeFalse();
        handler.Credentials.ShouldBeNull();
        handler.AutomaticDecompression.ShouldBe(DecompressionMethods.All);
        handler.ConnectTimeout.ShouldBe(expectedTimeout);
        handler.PooledConnectionLifetime.ShouldBe(TimeSpan.FromMinutes(2));
        handler.MaxResponseDrainSize.ShouldBe(0);
        handler.ConnectCallback.ShouldNotBeNull();
    }
}
