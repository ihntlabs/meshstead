using System.Net;
using System.Net.Sockets;
using Meshstead.Tools;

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

        public ValueTask<Stream> DialAsync(IPEndPoint endpoint, CancellationToken ct)
        {
            Calls.Add(endpoint);
            return ValueTask.FromResult<Stream>(new MemoryStream());
        }
    }

    private static readonly IReadOnlySet<string> NoHosts = new HashSet<string>();

    [Fact]
    public async Task the_connection_goes_to_the_address_that_was_checked()
    {
        var resolver = new ScriptedResolver().Answer("rebind.example", ["93.184.216.34"], ["10.0.0.5"]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, NoHosts, dial.DialAsync);

        await using var stream = await connector.ConnectAsync("rebind.example", 443, CancellationToken.None);

        dial.Calls.ShouldHaveSingleItem().ShouldBe(new IPEndPoint(IPAddress.Parse("93.184.216.34"), 443));
        resolver.Lookups.ShouldBe(["rebind.example"]);
    }

    [Fact]
    public async Task a_name_with_any_private_address_is_refused()
    {
        var resolver = new ScriptedResolver().Answer("mixed.example", ["93.184.216.34", "10.0.0.5"]);
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, NoHosts, dial.DialAsync);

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
        var connector = new GuardedConnector(resolver, NoHosts, dial.DialAsync);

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
        var connector = new GuardedConnector(resolver, new HashSet<string> { "nas.home" }, dial.DialAsync);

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
        var connector = new GuardedConnector(resolver, new HashSet<string> { "NAS.Test.", "bücher.example", " 10.0.0.30 " }, dial.DialAsync);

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
        var connector = new GuardedConnector(resolver, new HashSet<string> { "nas.test", "bücher.example", "*.evil.example" }, dial.DialAsync);

        await Should.ThrowAsync<FetchRefusedException>(() => connector.ConnectAsync(host, 80, CancellationToken.None).AsTask());
        dial.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_name_that_resolves_to_nothing_is_refused()
    {
        var resolver = new ScriptedResolver().Answer("empty.example", Array.Empty<string>());
        var dial = new RecordingDial();
        var connector = new GuardedConnector(resolver, NoHosts, dial.DialAsync);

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
        var connector = new GuardedConnector(resolver, NoHosts, GuardedConnector.DialAsync);

        await Should.ThrowAsync<FetchRefusedException>(() => connector.ConnectAsync("evil.example", port, CancellationToken.None).AsTask());

        // A connect that got through would be waiting in the listener's backlog by now.
        await Task.Delay(100);
        listener.Pending().ShouldBeFalse();
    }
}
