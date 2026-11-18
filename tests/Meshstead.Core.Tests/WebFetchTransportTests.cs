using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Meshstead.Tools;

namespace Meshstead.Core.Tests;

/// <summary>A lookup from a fixed map; any other name is not found. Records every lookup.</summary>
internal sealed class MapResolver(params (string Host, string Address)[] map) : IHostResolver
{
    public ConcurrentQueue<string> Lookups { get; } = new();

    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
    {
        Lookups.Enqueue(host);
        var found = map.Where(m => string.Equals(m.Host, host, StringComparison.OrdinalIgnoreCase)).Select(m => IPAddress.Parse(m.Address)).ToArray();
        return found.Length > 0 ? Task.FromResult(found) : throw new SocketException((int)SocketError.HostNotFound);
    }
}

/// <summary>
/// A private IPv4 address of one of this machine's own interfaces (10/8, 172.16/12, 192.168/16, carrier NAT): a
/// connection to it stays on the machine, the guard calls it the LAN, and its fixed floor does not refuse it. Null on a
/// machine with none.
/// </summary>
internal static class ThisMachine
{
    public static IPAddress? LanAddress() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(u => u.Address)
        .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !UrlGuard.IsPublic(a) && !GuardFloor.None.Refuses(a));

    /// <summary>
    /// <see cref="LanAddress"/>, or the test fails saying why. These are floor tests: a machine that cannot run them
    /// must say so, not skip them quietly.
    /// </summary>
    public static IPAddress RequireLanAddress() => LanAddress() ?? throw new InvalidOperationException(
        "This test needs a private IPv4 address (10/8, 172.16/12, 192.168/16 or carrier NAT) on one of this machine's own interfaces, other than loopback; it has none.");
}

/// <summary>
/// A TCP listener on 127.0.0.1 (or on <c>bind</c>) that can answer one HTTP request with a fixed page, and says what it
/// was asked.
/// </summary>
internal sealed class LoopbackPage : IDisposable
{
    private readonly TcpListener _listener;

    public LoopbackPage(IPAddress? bind = null)
    {
        _listener = new(bind ?? IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    public int Port { get; }

    /// <summary>Whether a connection is waiting, after giving one a moment to arrive.</summary>
    public async Task<bool> HasPendingAsync()
    {
        await Task.Delay(100);
        return _listener.Pending();
    }

    /// <summary>Accepts one connection, reads its request head, answers <paramref name="body"/>, and returns the head.</summary>
    public async Task<string> AnswerOneAsync(string body, CancellationToken ct, string contentType = "text/plain")
    {
        using var client = await _listener.AcceptTcpClientAsync(ct);
        var stream = client.GetStream();
        var head = new StringBuilder();
        var one = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one, ct) > 0)
            head.Append((char)one[0]);
        var bytes = Encoding.UTF8.GetBytes(body);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"), ct);
        await stream.WriteAsync(bytes, ct);
        return head.ToString();
    }

    public void Dispose() => _listener.Stop();
}

/// <summary>
/// The transport that ships, <see cref="WebFetchTransport"/>, with only the lookup scripted: its own handler, its own
/// guard and real sockets, against a listener on this machine. The web tests replace this transport, so these are the
/// tests that would catch it being built without the guard or without its floor. A listed host can no longer be on
/// loopback (the floor), so the rows that must connect use a private address of this machine's own (<see cref="ThisMachine"/>).
/// </summary>
public class WebFetchTransportTests
{
    private static WebFetchTransport Transport(IHostResolver resolver, params string[] allow) =>
        Transport(resolver, GuardFloor.None, allow);

    private static WebFetchTransport Transport(IHostResolver resolver, GuardFloor floor, params string[] allow) =>
        new(resolver, Options.Create(new WebFetchOptions { AllowHosts = allow }), floor);

    private static async Task<HttpResponseMessage> GetAsync(WebFetchTransport transport, string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await transport.Create().SendAsync(request, cts.Token);
    }

    /// <summary>This machine's private address, or the test fails saying why.</summary>
    private static IPAddress Own() => ThisMachine.RequireLanAddress();

    [Theory]
    [InlineData("evil.example")]
    [InlineData("localhost")]
    [InlineData("nas.test")]
    public async Task the_shipped_transport_will_not_connect_to_loopback(string host)
    {
        // nas.test is listed: before the floor, a listed host resolving to loopback was dialled.
        using var page = new LoopbackPage();
        using var transport = Transport(
            new MapResolver(("evil.example", "127.0.0.1"), ("localhost", "127.0.0.1"), ("nas.test", "127.0.0.1")), "nas.test");

        var e = await Should.ThrowAsync<HttpRequestException>(() => GetAsync(transport, $"http://{host}:{page.Port}/"));

        e.InnerException.ShouldBeOfType<FetchRefusedException>().Reason.ShouldBe(FetchRefusal.Local);
        (await page.HasPendingAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task the_shipped_transport_connects_to_an_allowed_lan_host()
    {
        var own = Own();
        using var page = new LoopbackPage(own);
        using var transport = Transport(new MapResolver(("nas.test", own.ToString())), "nas.test");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var answering = page.AnswerOneAsync("from the nas", cts.Token);
        using var response = await GetAsync(transport, $"http://nas.test:{page.Port}/");
        var head = await answering;

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldBe("from the nas");
        head.ShouldStartWith("GET / HTTP/1.1\r\n");
    }

    [Fact]
    public async Task web_fetch_keeps_its_words_for_a_refusal()
    {
        // The floor adds no sentence of its own to web_fetch: a listed host on loopback, and the machine Meshstead runs
        // on by its public address, get the words any address on the local network gets, and the job's own fault.
        var floor = new GuardFloor([], new HashSet<IPAddress> { IPAddress.Parse("93.184.216.40") });
        using var transport = Transport(new MapResolver(("nas.test", "127.0.0.1"), ("home.test", "93.184.216.40")), floor, "nas.test");
        var tool = new WebFetchTool(transport, []);

        (await tool.FetchAsync("http://nas.test:8080/", [], CancellationToken.None)).ShouldBe(new FetchAnswer(null, FetchFault.Own,
            "nas.test is on the local network or is a special address, so web_fetch won't connect to it."));
        (await tool.FetchAsync("https://home.test/", [], CancellationToken.None)).ShouldBe(new FetchAnswer(null, FetchFault.Own,
            "home.test is on the local network or is a special address, so web_fetch won't connect to it."));
    }

    [Fact]
    public void the_shipped_transport_builds_the_guarded_handler()
    {
        using var transport = Transport(new MapResolver());

        var handler = transport.Handler;

        handler.UseProxy.ShouldBeFalse();
        handler.AllowAutoRedirect.ShouldBeFalse();
        handler.UseCookies.ShouldBeFalse();
        handler.ConnectCallback.ShouldNotBeNull();
    }

    private static ServiceProvider Tools(IHostResolver resolver, params (string Key, string Value)[] settings)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value))
            .Build();
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(config)
            .AddSingleton(resolver)
            .AddMeshsteadTools(config);
        services.Single(d => d.ServiceType == typeof(IWebFetchTransport)).ImplementationType.ShouldBe(typeof(WebFetchTransport));
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task add_meshstead_tools_registers_the_shipped_transport_with_the_configured_allow_list()
    {
        var own = Own();
        using var page = new LoopbackPage(own);
        await using var provider = Tools(new MapResolver(("nas.test", own.ToString()), ("evil.example", own.ToString())),
            ($"{WebFetchOptions.Section}:AllowHosts:0", "nas.test"));

        var transport = provider.GetRequiredService<IWebFetchTransport>().ShouldBeOfType<WebFetchTransport>();
        await Should.ThrowAsync<HttpRequestException>(() => GetAsync(transport, $"http://evil.example:{page.Port}/"));
        (await page.HasPendingAsync()).ShouldBeFalse();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var answering = page.AnswerOneAsync("ok", cts.Token);
        using var response = await GetAsync(transport, $"http://nas.test:{page.Port}/");
        await answering;
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task add_meshstead_tools_gives_the_shipped_transport_the_configured_host_addresses()
    {
        // Needs nothing of this machine: the floor refuses before any dial. 203.0.113.10 is a documentation address,
        // never routed; only a transport built without the floor would try it (and then time out, red).
        await using var provider = Tools(new MapResolver(("nas.test", "203.0.113.10")),
            ($"{WebFetchOptions.Section}:AllowHosts:0", "nas.test"),
            ($"{GuardFloor.Section}:HostAddresses", "203.0.113.10"));

        var transport = provider.GetRequiredService<IWebFetchTransport>().ShouldBeOfType<WebFetchTransport>();
        var e = await Should.ThrowAsync<HttpRequestException>(() => GetAsync(transport, "http://nas.test:8080/"));

        e.InnerException.ShouldBeOfType<FetchRefusedException>().Reason.ShouldBe(FetchRefusal.Local);
        provider.GetRequiredService<GuardFloor>().Refuses(IPAddress.Parse("203.0.113.10")).ShouldBeTrue();
    }

    [Fact]
    public async Task add_meshstead_tools_gives_the_shipped_transport_the_subnets_of_this_machines_interfaces()
    {
        // The same listed host and the same address the allow-list test connects to, with the interfaces floor on,
        // as compose sets it.
        var own = Own();
        using var page = new LoopbackPage(own);
        await using var provider = Tools(new MapResolver(("nas.test", own.ToString())),
            ($"{WebFetchOptions.Section}:AllowHosts:0", "nas.test"),
            ($"{GuardFloor.Section}:FloorFromInterfaces", "true"));

        var transport = provider.GetRequiredService<IWebFetchTransport>().ShouldBeOfType<WebFetchTransport>();
        var e = await Should.ThrowAsync<HttpRequestException>(() => GetAsync(transport, $"http://nas.test:{page.Port}/"));

        e.InnerException.ShouldBeOfType<FetchRefusedException>().Reason.ShouldBe(FetchRefusal.Local);
        (await page.HasPendingAsync()).ShouldBeFalse();
        provider.GetRequiredService<GuardFloor>().Refuses(own).ShouldBeTrue();
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessWideProxyCollection
{
    public const string Name = "process-wide proxy settings";
}

/// <summary>
/// Changes the process's proxy settings, so it runs in a collection that xunit runs on its own, after every other
/// collection, with nothing alongside it.
/// </summary>
[Collection(ProcessWideProxyCollection.Name)]
public class WebFetchProxyTests
{
    [Fact]
    public async Task a_proxy_in_the_environment_changes_nothing()
    {
        // HTTP_PROXY and ALL_PROXY are what HttpClient.DefaultProxy is read from; a handler reads it when it first
        // sends, so the transport is built after the settings change. Were the proxy used, the guard would be asked to
        // dial the proxy, and would vet the proxy's address and not the page's.
        var before = HttpClient.DefaultProxy;
        var envBefore = (Environment.GetEnvironmentVariable("HTTP_PROXY"), Environment.GetEnvironmentVariable("ALL_PROXY"));
        try
        {
            Environment.SetEnvironmentVariable("HTTP_PROXY", "http://proxy.test:3128");
            Environment.SetEnvironmentVariable("ALL_PROXY", "http://proxy.test:3128");
            HttpClient.DefaultProxy = new WebProxy("http://proxy.test:3128");

            // The page is on this machine's own private address: a listed host can't be on loopback (the floor).
            var own = ThisMachine.RequireLanAddress();
            using var page = new LoopbackPage(own);
            var resolver = new MapResolver(("nas.test", own.ToString()), ("proxy.test", own.ToString()));
            using var transport = new WebFetchTransport(resolver, Options.Create(new WebFetchOptions { AllowHosts = ["nas.test", "proxy.test"] }), GuardFloor.None);
            var tool = new WebFetchTool(transport, []);
            var ctx = new TurnContext(new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()), new ThreadId(Guid.NewGuid()),
                new PersonId(Guid.NewGuid()), new HashSet<PersonId>(), new AgentId("jules"), null, [], new TurnId(Guid.NewGuid()));
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            var answering = page.AnswerOneAsync("direct", cts.Token);
            var result = await tool.InvokeAsync(new ToolCall("c1", "web_fetch", $$"""{"url":"http://nas.test:{{page.Port}}/"}"""), ctx,
                new ServiceCollection().BuildServiceProvider(), cts.Token);
            var head = await answering;

            result.Content.ShouldBe("direct");
            resolver.Lookups.ShouldBe(["nas.test"]);
            head.ShouldStartWith("GET / HTTP/1.1\r\n", Case.Sensitive, "a request to a proxy names the whole address, not just the path");
        }
        finally
        {
            HttpClient.DefaultProxy = before;
            Environment.SetEnvironmentVariable("HTTP_PROXY", envBefore.Item1);
            Environment.SetEnvironmentVariable("ALL_PROXY", envBefore.Item2);
        }
    }
}
