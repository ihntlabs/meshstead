using System.Net;
using System.Net.Sockets;
using System.Text;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Egress;
using Wolverine;

namespace Meshstead.Web.Tests.Egress;

/// <summary>The egress gate as the host registers it: the floor from its settings, the policy from the store, the listener on its port.</summary>
[Collection("meshstead")]
public class EgressGateWiringTests(MeshsteadFixture f) : IAsyncLifetime
{
    private const string Token = "egress-token-0123456789-abcdefghijkl";
    private static readonly IPAddress Public = IPAddress.Parse("93.184.216.34");
    private static readonly IPAddress HostPublic = IPAddress.Parse("93.184.216.40");
    // The sandbox service, as Meshstead:Sandbox:Url names it; the test writes its preambles from this address.
    private static readonly IPAddress SandboxAddress = IPAddress.Parse("127.0.0.2");

    public async ValueTask InitializeAsync() => await f.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<IAlbaHost> StartHost(int port, IHostResolver resolver, EgressDial dial, params (string Key, string Value)[] settings) =>
        AlbaHost.For<Program>(x =>
        {
            x.UseSetting("ConnectionStrings:Meshstead", f.ConnectionString);
            x.UseSetting("Meshstead:DataDir", f.DataDir);
            x.UseSetting("Meshstead:PublicUrl", "https://meshstead.test");
            x.UseSetting("Meshstead:Sandbox:Url", $"http://{SandboxAddress}:8090");
            x.UseSetting("Meshstead:Sandbox:Token", new string('t', SandboxOptions.MinTokenLength));
            x.UseSetting("Meshstead:Egress:Token", Token);
            x.UseSetting("Meshstead:Egress:Port", port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach (var (key, value) in settings) x.UseSetting(key, value);
            x.ConfigureServices(services =>
            {
                services.DisableAllExternalWolverineTransports();
                services.AddSingleton(resolver);
                services.AddSingleton(dial);
            });
        });

    /// <summary>
    /// The gate the host builds: its connector holds the floor from <c>Meshstead:Egress:HostAddresses</c>, so a name resolving to the machine's
    /// own public address is refused while another public name connects; the egress token is a secret no name may carry; it serves only the
    /// sandbox service at <c>Meshstead:Sandbox:Url</c>'s host, so the same preamble from another address is closed unanswered; and its policy is
    /// the stored org and room, read by the Marten source, not the closed default.
    /// </summary>
    [Fact]
    public async Task the_host_builds_the_gate_with_its_floor_its_token_its_peer_and_the_stored_policy()
    {
        var resolver = new Names(("self.test", HostPublic), ("pypi.test", Public));
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        var dial = new EgressDial(async (endpoint, ct) =>
        {
            if (!endpoint.Equals(new IPEndPoint(Public, 443))) throw new SocketException((int)SocketError.ConnectionRefused);
            var client = new TcpClient();
            await client.ConnectAsync((IPEndPoint)upstream.LocalEndpoint, ct);
            return client.GetStream();
        });
        var port = FreePort();
        await using var host = await StartHost(port, resolver, dial, ("Meshstead:Egress:HostAddresses", HostPublic.ToString()));
        host.Services.GetRequiredService<IEgressPolicySource>().ShouldBeOfType<MartenEgressPolicySource>();
        var (org, room) = await StoreAsync(host.DocumentStore(), RoomKind.Private);
        var key = WorkspaceKey.ForPerson(Guid.NewGuid(), "helper");
        using var window = await host.Services.GetRequiredService<EgressWindows>().OpenAsync(key, org, room, default);

        (await AskAsync(port, key, "self.test")).ShouldBe("NO Local");
        (await AskAsync(port, key, Token + ".pypi.test")).ShouldBe("NO CarriesKey");
        (await AskAsync(port, key, "pypi.test", from: IPAddress.Loopback)).ShouldBeNull();
        (await AskAsync(port, key, "pypi.test")).ShouldBe("OK");
        resolver.Lookups.ShouldBe(["self.test", "pypi.test"]);
    }

    /// <summary>The broker the host builds follows an API's redirects, through the production hop transport and the gate's one dialer.</summary>
    [Fact]
    public async Task the_host_builds_the_broker_with_the_gates_dialer_and_the_production_hop_transport()
    {
        await using var host = await StartHost(FreePort(), new Names(), EgressDial.Tcp);

        var broker = host.Services.GetRequiredService<Meshstead.Tools.Git.GitHttpBroker>();
        broker.FollowsRedirects.ShouldBeTrue();
        host.Services.GetRequiredService<Meshstead.Tools.Git.IApiHopTransport>().ShouldBeOfType<Meshstead.Tools.Git.EgressHopTransport>();
        // One dialer, so one attempt cap per workspace: a hop spends what the listener's connections spend.
        broker.Dialer.ShouldBeSameAs(host.Services.GetRequiredService<EgressListener>().Dialer);
    }

    /// <summary>
    /// The org's switch, for a private chat and a shared room alike (the room's kind is not read); a room that is missing, of another org
    /// or being deleted, and a missing org, read as off.
    /// </summary>
    [Theory]
    [InlineData("an org stored before the switch existed, a private chat", true)]
    [InlineData("an org as an admin set it up, a private chat", true)]
    [InlineData("an org whose admin turned network off", false)]
    [InlineData("a shared room", true)]
    [InlineData("a shared room of an org whose admin turned network off", false)]
    [InlineData("a missing room", false)]
    [InlineData("a missing org", false)]
    [InlineData("a room of another org", false)]
    [InlineData("a shared room being deleted", false)]
    public async Task the_policy_is_read_from_the_stored_org_and_room(string row, bool orgOn)
    {
        var store = f.Host.DocumentStore();
        var (org, room) = await StoreAsync(store, row.StartsWith("a shared room", StringComparison.Ordinal) ? RoomKind.Shared : RoomKind.Private,
            deleting: row == "a shared room being deleted");
        var source = f.Host.Services.GetRequiredService<IEgressPolicySource>();
        var turnedOff = row.EndsWith("whose admin turned network off", StringComparison.Ordinal);
        if (turnedOff) (await source.ReadAsync(org, room, default)).OrgOn.ShouldBeTrue("the row's premise: on before the admin turns it off");
        await using (var s = store.LightweightSession())
        {
            if (row.StartsWith("an org stored before", StringComparison.Ordinal))
                s.QueueSqlCommand($"update {store.Options.DatabaseSchemaName}.mt_doc_organization set data = data - 'WorkspaceNetworkOff' - 'workspaceNetworkOff' - 'WorkspaceNetworkRestricted' - 'workspaceNetworkRestricted' - 'WorkspaceNetworkPresets' - 'workspaceNetworkPresets' - 'WorkspaceNetworkAllowedHosts' - 'workspaceNetworkAllowedHosts' where id = ?", org.Value);
            if (turnedOff && await s.LoadAsync<Organization>(org.Value) is { } off)
            {
                off.WorkspaceNetworkOff = true;
                s.Store(off);
            }
            if (row == "a missing room") s.Delete<Room>(room.Value);
            if (row == "a missing org") s.Delete<Organization>(org.Value);
            if (row == "a room of another org" && await s.LoadAsync<Room>(room.Value) is { } moved)
            {
                moved.OrgId = Guid.NewGuid();
                s.Store(moved);
            }
            await s.SaveChangesAsync();
        }
        if (row.StartsWith("an org stored before", StringComparison.Ordinal))
            await using (var q = store.QuerySession())
                (await q.QueryAsync<string>($"select data::text from {store.Options.DatabaseSchemaName}.mt_doc_organization where id = ?", org.Value))
                    .Single().ShouldNotContain("WorkspaceNetwork", Case.Insensitive);

        var policy = await f.Host.Services.GetRequiredService<IEgressPolicySource>().ReadAsync(org, room, default);

        policy.ShouldBe(new EgressPolicy(orgOn), row);
    }

    [Fact]
    public async Task a_short_egress_token_stops_startup_without_printing_it()
    {
        const string shortToken = "egress-but-short-0123456789";
        var ex = await Should.ThrowAsync<Microsoft.Extensions.Options.OptionsValidationException>(async () =>
        {
            await using var host = await StartHost(FreePort(), new Names(), EgressDial.Tcp, ("Meshstead:Egress:Token", shortToken));
        });
        ex.Message.ShouldBe($"Meshstead:Egress:Token must be at least {EgressWire.MinTokenLength} and at most {EgressWire.MaxTokenLength} printable characters with no spaces, or unset.");
        ex.ToString().ShouldNotContain(shortToken);
    }

    private static async Task<(OrgId Org, RoomId Room)> StoreAsync(IDocumentStore store, RoomKind kind, bool networkOff = false, bool deleting = false)
    {
        var org = new Organization { Id = Guid.NewGuid(), Name = "Test org", WorkspaceNetworkOff = networkOff };
        var room = new Room { Id = Guid.NewGuid(), OrgId = org.Id, Kind = kind, Name = "Room", DeletingAt = deleting ? DateTimeOffset.UtcNow : null };
        await using var s = store.LightweightSession();
        s.Store(org);
        s.Store(room);
        await s.SaveChangesAsync();
        return (new OrgId(org.Id), new RoomId(room.Id));
    }

    /// <summary>Writes a preamble as the sandbox service would (from its address, unless <paramref name="from"/>), and reads the answer line.</summary>
    private static async Task<string?> AskAsync(int port, string key, string host, IPAddress? from = null)
    {
        using var client = new TcpClient(new IPEndPoint(from ?? SandboxAddress, 0));
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"{EgressWire.Version} {Token} {key} CONNECT {host} 443\n"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var line = new List<byte>();
        var one = new byte[1];
        while (await stream.ReadAsync(one, timeout.Token) == 1 && one[0] != (byte)'\n') line.Add(one[0]);
        return line.Count == 0 ? null : Encoding.ASCII.GetString([.. line]);
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    /// <summary>Answers only the names it was given; every other name is not found. Records every lookup.</summary>
    private sealed class Names(params (string Host, IPAddress Address)[] names) : IHostResolver
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lookups { get; } = new();

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            Lookups.Enqueue(host);
            return names.FirstOrDefault(n => n.Host == host) is { Address: { } a } ? Task.FromResult<IPAddress[]>([a])
                : throw new SocketException((int)SocketError.HostNotFound);
        }
    }
}
