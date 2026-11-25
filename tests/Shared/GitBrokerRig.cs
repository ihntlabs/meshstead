using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Meshstead.Tools;
using Meshstead.Tools.Git;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshstead.TestSupport;

/// <summary>
/// The core's side of the credential-brokered Git contract, over the production pieces: a real <see cref="EgressListener"/> (the
/// same class the hosted gate runs) with a strict resolver that answers only <see cref="TestGitServer.Hosts"/>, a loopback dial that
/// maps the provider's public test address to the <see cref="TestGitServer"/>, and the real <see cref="GitHttpBroker"/> whose
/// upstream transport is the production <see cref="GuardedGitUpstreamTransport"/>: the rig overrides only the handler's
/// <c>ConnectCallback</c> (the loopback dial) and its certificate validation (trust the fixture's test CA), so the no-redirect,
/// no-decompression, no-pooling, HTTP/1.1-exact settings stay in the end-to-end path. Production address and certificate rules are
/// untouched. The <see cref="EgressWindows"/> the listener decides under is the caller's own: the Web seal rows hand it the test
/// host's (the windows <c>CommandRun</c> opens), the microVM rows one of their own.
/// </summary>
public sealed class GitBrokerRig : IAsyncDisposable
{
    /// <summary>The public test address the egress suites use for names a dial maps to loopback.</summary>
    public static readonly IPAddress Public = IPAddress.Parse("93.184.216.34");

    private readonly TcpListener _core = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private EgressListener? _listener;

    private GitBrokerRig(TestGitServer server) => Server = server;

    public TestGitServer Server { get; }

    /// <summary>What the rig's own windows and listener log: the core-side sink the contract scans. A caller building its own
    /// <see cref="EgressWindows"/> passes <see cref="WindowsLog"/> to it, so its lines land here too.</summary>
    public RecordingLogger<EgressWindows> WindowsLog { get; } = new();

    public RecordingLogger<EgressListener> ListenerLog { get; } = new();

    /// <summary>Every line the rig's loggers hold, formatted.</summary>
    public IReadOnlyList<string> LoggedText => [.. WindowsLog.Texts(), .. ListenerLog.Texts()];

    /// <summary>The core address a sandbox service takes as its egress core: <c>host:port</c>.</summary>
    public string Address => "127.0.0.1:" + ((IPEndPoint)_core.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static async Task<GitBrokerRig> StartAsync(string account, string token)
    {
        var rig = new GitBrokerRig(await TestGitServer.StartAsync(account, token));
        rig._core.Start();
        _ = rig.AcceptAsync();
        return rig;
    }

    /// <summary>The production listener over <paramref name="windows"/>, deciding and brokering every connection the sandbox relays.
    /// One listener serves the rig's whole life; a class fixture calls this per test, and the first call wins.</summary>
    public void Serve(EgressWindows windows)
    {
        if (_listener is not null) return;
        var resolver = new FixtureNames(Public);
        var options = Options.Create(new EgressOptions { Token = SandboxEgressArgs.Token });
        var dialer = new EgressDialer(resolver, GuardFloor.None, new EgressDial(DialAsync), options, TimeProvider.System);
        _listener = new EgressListener(
            windows,
            new EgressPeers(IPAddress.Loopback.ToString(), (_, _) => throw new InvalidOperationException("a literal is never looked up"),
                TimeProvider.System),
            dialer,
            options,
            TimeProvider.System,
            ListenerLog,
            new GitHttpBroker(new LoopbackGitUpstream(Server, resolver), TimeProvider.System, dialer, new TrustingHops(new EgressHopTransport(dialer), Server)));
    }

    private async ValueTask<Stream> DialAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        if (!endpoint.Equals(new IPEndPoint(Public, 443))) throw new SocketException((int)SocketError.ConnectionRefused);
        var client = new TcpClient();
        await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, Server.Port), ct);
        return client.GetStream();
    }

    /// <summary>The rig's own accept loop, on loopback only: each connection goes to <see cref="EgressListener.ServeAsync"/>.</summary>
    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var socket = await _core.AcceptSocketAsync(_stop.Token);
                if (_listener is { } listener) _ = listener.ServeAsync(socket, _stop.Token);
                else socket.Dispose();
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _core.Stop();
        await Server.DisposeAsync();
    }

    /// <summary>Answers only the fixture's names; every other is not found.</summary>
    private sealed class FixtureNames(IPAddress address) : IHostResolver
    {
        public Task<IPAddress[]> ResolveAsync(string name, CancellationToken ct) =>
            TestGitServer.Hosts.Contains(name, StringComparer.OrdinalIgnoreCase)
                ? Task.FromResult(new[] { address })
                : throw new SocketException((int)SocketError.HostNotFound);
    }

    /// <summary>
    /// The broker's upstream in this rig: <see cref="GuardedGitUpstreamTransport.Create"/> exactly as production builds it, then the
    /// only two test answers - connect to the loopback fixture, and trust the fixture's test CA. Everything else the production
    /// handler sets (no proxy, no redirect, no cookies, no credentials, decompression off, no pooled reuse) stays in the path.
    /// </summary>
    /// <summary>An empty allow-list: the wrapped connector answers no host itself; the loopback dial is the only upstream path.</summary>
    private static readonly FrozenSet<string> NoAllowedHosts = FrozenSet<string>.Empty;

    private sealed class LoopbackGitUpstream(TestGitServer server, IHostResolver resolver) : IGitUpstreamTransport
    {
        public HttpMessageHandler Create()
        {
            // The production handler exactly as the broker builds it, then the only two test answers. The connector the transport
            // wraps is never reached (the ConnectCallback below replaces it); it exists so the handler is the production object.
            var handler = (SocketsHttpHandler)new GuardedGitUpstreamTransport(new GuardedConnector(resolver, NoAllowedHosts,
                static (_, _) => throw new InvalidOperationException("the test upstream dials through its ConnectCallback"),
                GuardFloor.None)).Create();
            handler.ConnectCallback = async (ctx, ct) =>
            {
                if (!TestGitServer.Hosts.Contains(ctx.DnsEndPoint.Host, StringComparer.Ordinal) || ctx.DnsEndPoint.Port != 443)
                    throw new HttpRequestException("the test upstream answers the fixture's hosts on 443 only");
                var tcp = new TcpClient();
                await tcp.ConnectAsync(server.DialTo, ct);
                return tcp.GetStream();
            };
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) => Trusts(server, cert, errors);
            return handler;
        }
    }

    /// <summary>The redirects' hosts in this rig: the production hop handler, which dials through the gate, trusting the fixture's CA.</summary>
    private sealed class TrustingHops(EgressHopTransport production, TestGitServer server) : IApiHopTransport
    {
        public HttpMessageHandler Create(EgressConnection hop, CancellationToken stopping)
        {
            var handler = production.CreateHandler(hop, stopping);
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) => Trusts(server, cert, errors);
            return handler;
        }
    }

    /// <summary>The fixture's CA in place of the system's, and nothing else let off: the name must still be the certificate's.</summary>
    private static bool Trusts(TestGitServer server, X509Certificate? certificate, SslPolicyErrors errors)
    {
        if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0 || certificate is not X509Certificate2 leaf) return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(server.Ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(leaf);
    }

    /// <summary>Keeps every line logged: its formatted message and every structured value, as text.</summary>
    public sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, IReadOnlyList<string> Values)> _lines = new();

        public IReadOnlyList<(LogLevel Level, string Message, IReadOnlyList<string> Values)> Lines => [.. _lines];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs ? pairs.Select(p => $"{p.Key}={p.Value}").ToList() : [];
            if (exception is not null) values.Add(exception.ToString());
            _lines.Enqueue((logLevel, formatter(state, exception), values));
        }

        public IEnumerable<string> Texts() => _lines.SelectMany(l => l.Values.Prepend(l.Message));
    }
}
