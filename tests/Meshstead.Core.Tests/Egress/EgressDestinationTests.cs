using System.Net;
using System.Net.Sockets;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Egress;

public class EgressDestinationTests
{
    private static readonly OrgId Org = new(Guid.Parse("0a000000-0000-0000-0000-000000000010"));
    private static readonly RoomId Room = new(Guid.Parse("0e000000-0000-0000-0000-000000000010"));
    private static readonly IPAddress LanIp = IPAddress.Parse("10.0.0.42");
    private static readonly IPAddress PublicIp = IPAddress.Parse("93.184.216.34");

    [Theory]
    [InlineData("10.0.0.12:22", null, "10.0.0.12", 22)]
    [InlineData("db.neon.tech:5432", 22, "db.neon.tech", 5432)]
    [InlineData("10.0.0.15", 22, "10.0.0.15", 22)]
    [InlineData("[fd00::10]:22", null, "fd00::10", 22)]
    [InlineData("PVE1.LAN.:2222", null, "pve1.lan", 2222)]
    public void try_parse_endpoint_accepts_valid_inputs(string raw, int? defaultPort, string expectedHost, int expectedPort)
    {
        NetworkEndpointHelper.TryParseEndpoint(raw, defaultPort, out var host, out var port, out var error).ShouldBeTrue(error);
        host.ShouldBe(expectedHost);
        port.ShouldBe(expectedPort);
    }

    [Theory]
    [InlineData("10.0.0.12", null)]
    [InlineData("https://10.0.0.12:22", 22)]
    [InlineData("10.0.0.12:0", null)]
    [InlineData("10.0.0.12:70000", null)]
    [InlineData("user@10.0.0.12:22", null)]
    public void try_parse_endpoint_rejects_invalid_inputs(string raw, int? defaultPort)
    {
        NetworkEndpointHelper.TryParseEndpoint(raw, defaultPort, out _, out _, out var error).ShouldBeFalse();
        error.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task listed_lan_and_public_non_443_destinations_dial_and_cut_through_egress_windows()
    {
        var admin = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow;
        var resolver = new StubResolver(new Dictionary<string, IPAddress[]>
        {
            ["pve1.lan"] = [LanIp],
            ["db.example.com"] = [PublicIp],
        });

        var lanBuilt = await NetworkEndpointHelper.ResolveAndBuildAsync(Org.Value, "pve1.lan", 22, admin, at, null, resolver, GuardFloor.None, default);
        lanBuilt.Error.ShouldBeNull();
        lanBuilt.IsPublic.ShouldBeFalse();
        lanBuilt.Destination.ShouldNotBeNull();
        lanBuilt.Destination.Addresses.ShouldBe(["10.0.0.42"]);

        var pubBuilt = await NetworkEndpointHelper.ResolveAndBuildAsync(Org.Value, "db.example.com", 5432, admin, at, null, resolver, GuardFloor.None, default);
        pubBuilt.Error.ShouldBeNull();
        pubBuilt.IsPublic.ShouldBeTrue();
        pubBuilt.Destination.ShouldNotBeNull();
        pubBuilt.Destination.Addresses.ShouldBeEmpty();

        var policy = new EgressPolicy(
            OrgOn: true,
            Destinations: new Dictionary<(string Host, int Port), ApprovedDestination?>
            {
                [(lanBuilt.Destination.Host, lanBuilt.Destination.Port)] = ApprovedDestination.Of(lanBuilt.Destination),
                [(pubBuilt.Destination.Host, pubBuilt.Destination.Port)] = null,
            });

        var dialled = new List<IPEndPoint>();
        var dial = new EgressDial((ep, _) =>
        {
            dialled.Add(ep);
            return ValueTask.FromResult<Stream>(new MemoryStream());
        });
        var options = Microsoft.Extensions.Options.Options.Create(new EgressOptions());
        var dialer = new EgressDialer(resolver, GuardFloor.None, dial, options, TimeProvider.System);
        var windows = new EgressWindows(new StaticPolicySource(policy));
        var key = WorkspaceKey.ForPerson(Guid.NewGuid(), "helper");

        using var window = await windows.OpenAsync(key, Org, Room, default);

        // Unlisted port 22 is still refused.
        using (var blocked = windows.Register(key))
            blocked.Admit(EgressKind.Connect, "other.example.com", 22, false, 64)?.Refused.ShouldBe(EgressRefusal.Port);

        // Listed LAN destination dials its pinned LAN IP.
        using var lanConn = windows.Register(key);
        lanConn.Admit(EgressKind.Connect, "PVE1.LAN", 22, false, 64).ShouldBeNull();
        var (lanUpstream, lanAnswer) = await dialer.DialAsync(lanConn, "pve1.lan", 22, default);
        lanAnswer.ShouldBe(EgressAnswer.Ok);
        lanUpstream.ShouldNotBeNull();
        dialled[^1].ShouldBe(new IPEndPoint(LanIp, 22));

        // Listed public non-443 destination dials public DNS resolution.
        using var pubConn = windows.Register(key);
        pubConn.Admit(EgressKind.Connect, "db.example.com", 5432, false, 64).ShouldBeNull();
        var (pubUpstream, pubAnswer) = await dialer.DialAsync(pubConn, "db.example.com", 5432, default);
        pubAnswer.ShouldBe(EgressAnswer.Ok);
        pubUpstream.ShouldNotBeNull();
        dialled[^1].ShouldBe(new IPEndPoint(PublicIp, 5432));

        // Removing the destination via CutDestination immediately cuts the open tunnel and drops it from the active window.
        windows.CutDestination(Org, "pve1.lan", 22);
        lanConn.Cut.IsCancellationRequested.ShouldBeTrue();
        lanConn.End.ShouldBe(EgressEnd.SwitchedOff);
        pubConn.Cut.IsCancellationRequested.ShouldBeFalse();

        using var afterRemoval = windows.Register(key);
        afterRemoval.Admit(EgressKind.Connect, "pve1.lan", 22, false, 64)?.Refused.ShouldBe(EgressRefusal.Port);
    }

    private sealed class StaticPolicySource(EgressPolicy policy) : IEgressPolicySource
    {
        public Task<EgressPolicy> ReadAsync(OrgId org, RoomId room, CancellationToken ct) => Task.FromResult(policy);
    }

    private sealed class StubResolver(Dictionary<string, IPAddress[]> map) : IHostResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
            Task.FromResult(map.TryGetValue(host.ToLowerInvariant(), out var ips) ? ips : []);
    }
}
