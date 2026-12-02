using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Meshstead.Connections;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.Git;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshstead.Core.Tests.Egress;

/// <summary>
/// The core's egress gate on loopback, with nothing real behind it: a strict resolver that answers only the names a test seeds and records
/// every lookup, a dial that reaches only <see cref="Public"/> (a loopback echo upstream) and records every address it was given, a policy
/// source the test sets, and recording loggers. The sandbox service is the test, writing preambles to <see cref="Endpoint"/>.
/// </summary>
internal sealed class EgressHarness : IAsyncDisposable
{
    /// <summary>The egress token: long enough for the wire, and shaped like no well-known key.</summary>
    public const string Token = "egress-token-0123456789-abcdefghijkl";

    /// <summary>The public test address <c>GuardedConnectorTests</c> uses; the dial maps it, on 443, to the loopback upstream.</summary>
    public static readonly IPAddress Public = IPAddress.Parse("93.184.216.34");

    /// <summary>The machine Meshstead runs on, as <c>MESHSTEAD_HOST_ADDRESSES</c> would list it: a LAN address and a public one.</summary>
    public static readonly IPAddress HostLan = IPAddress.Parse("192.168.1.20");
    public static readonly IPAddress HostPublic = IPAddress.Parse("93.184.216.40");

    /// <summary>A core inside compose: its own bridges (the core, Postgres and sandbox networks) and the machine's addresses.</summary>
    public static GuardFloor ComposeFloor { get; } = new(
        [(IPAddress.Parse("172.20.0.0"), 16), (IPAddress.Parse("172.22.0.0"), 16), (IPAddress.Parse("172.23.0.0"), 16)],
        new HashSet<IPAddress> { HostLan, HostPublic });

    public static readonly OrgId Org = new(Guid.Parse("0f000000-0000-0000-0000-000000000001"));
    public static readonly OrgId OtherOrg = new(Guid.Parse("0f000000-0000-0000-0000-000000000002"));
    public static readonly RoomId Private = new(Guid.Parse("0e000000-0000-0000-0000-000000000001"));
    public static readonly RoomId Shared = new(Guid.Parse("0e000000-0000-0000-0000-000000000002"));
    public static readonly string Person = WorkspaceKey.ForPerson(Guid.Parse("0a000000-0000-0000-0000-000000000001"), "helper");
    public static readonly string OtherPerson = WorkspaceKey.ForPerson(Guid.Parse("0a000000-0000-0000-0000-000000000002"), "helper");
    /// <summary>A shared room agent's workspace.</summary>
    public static readonly string Room = WorkspaceKey.ForRoom(Shared.Value, "helper");

    private readonly TcpListener _server = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();

    private EgressHarness(EgressOptions options, TimeProvider time, EgressPeers? peers, IReadOnlyList<string> held, IReadOnlyList<IGitConnectionKind>? git)
    {
        Options = options;
        Peers = peers ?? new(IPAddress.Loopback.ToString(), (_, _) => throw new InvalidOperationException("a literal is never looked up"),
            TimeProvider.System);
        Time = time;
        Windows = new EgressWindows(Policies, [new EgressTokenSecret(Microsoft.Extensions.Options.Options.Create(options)), new HeldSecrets(held)],
            WindowsLog, time, git is { Count: > 0 } providers ? new GitProviderCatalog(providers) : null);
        Upstream = new StubGitUpstream();
        var set = Microsoft.Extensions.Options.Options.Create(options);
        Listener = new EgressListener(Windows, Peers, new EgressDialer(Resolver, ComposeFloor, new EgressDial(Dial.DialAsync), set, time), set, time,
            ListenerLog, new GitHttpBroker(Upstream, time));
    }

    public EgressOptions Options { get; }
    public TimeProvider Time { get; }
    public Policies Policies { get; } = new();
    /// <summary>
    /// The sandbox service is the test, on <see cref="IPAddress.Loopback"/> unless a test gives its own: a client bound to another loopback
    /// address is not it.
    /// </summary>
    public EgressPeers Peers { get; }
    public StrictResolver Resolver { get; } = new();
    public LoopbackDial Dial { get; } = new();
    public RecordingLogger<EgressWindows> WindowsLog { get; } = new();
    public RecordingLogger<EgressListener> ListenerLog { get; } = new();
    public EgressWindows Windows { get; }
    public EgressListener Listener { get; }
    /// <summary>The broker's upstream in this harness: a stub the tests queue answers on and inspect requests on; nothing real is reached.</summary>
    public StubGitUpstream Upstream { get; }
    public IPEndPoint Endpoint => (IPEndPoint)_server.LocalEndpoint;

    public static async Task<EgressHarness> StartAsync(Action<EgressOptions>? configure = null, TimeProvider? time = null, EgressPeers? peers = null,
        IReadOnlyList<IGitConnectionKind>? git = null, params string[] held)
    {
        var options = new EgressOptions { Token = Token };
        configure?.Invoke(options);
        var harness = new EgressHarness(options, time ?? TimeProvider.System, peers, held, git);
        harness.Resolver.Seed("pypi.test", Public);
        await harness.Dial.StartAsync();
        harness._server.Start();
        _ = harness.AcceptAsync();
        return harness;
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var socket = await _server.AcceptSocketAsync(_stop.Token);
                _ = Listener.ServeAsync(socket, _stop.Token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    /// <summary>A window for one command of <paramref name="key"/> in <paramref name="room"/>, as <c>CommandRun</c> opens one.</summary>
    public Task<EgressWindow> OpenAsync(string? key = null, RoomId? room = null, OrgId? org = null) =>
        Windows.OpenAsync(key ?? Person, org ?? Org, room ?? Private, CancellationToken.None);

    /// <summary>
    /// A window that resolved its Git transports as <paramref name="resolveGit"/> answers, as a command carrying Git transport
    /// descriptors opens one (Task 5). The resolver may block: the window is registered pending before it runs.
    /// </summary>
    public Task<EgressWindow> OpenGitAsync(Func<CancellationToken, Task<IReadOnlyList<GitTransportOption>>> resolveGit, string? key = null,
        RoomId? room = null, OrgId? org = null) =>
        Windows.OpenAsync(key ?? Person, org ?? Org, room ?? Private, resolveGit, CancellationToken.None);

    public static string Preamble(string key, string host, int port = 443, string kind = "CONNECT", string token = Token) =>
        $"{EgressWire.Version} {token} {key} {kind} {host} {port}\n";

    /// <summary>Connects as the sandbox service would, writes <paramref name="preamble"/>, and reads the answer line (null: closed with none).</summary>
    public async Task<Asked> SendAsync(string preamble, IPAddress? from = null)
    {
        var client = new TcpClient(new IPEndPoint(from ?? IPAddress.Loopback, 0));
        await client.ConnectAsync(Endpoint);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(preamble));
        return new Asked(client, stream, await ReadLineAsync(stream));
    }

    public Task<Asked> AskAsync(string host, int port = 443, string? key = null, string kind = "CONNECT") =>
        SendAsync(Preamble(key ?? Person, host, port, kind));

    /// <summary>One line up to its <c>\n</c>, without it; null when the stream closed first. Ten seconds at most.</summary>
    public static async Task<string?> ReadLineAsync(Stream stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var bytes = new List<byte>();
        var one = new byte[1];
        while (await stream.ReadAsync(one, timeout.Token) == 1)
        {
            if (one[0] == (byte)'\n') return Encoding.ASCII.GetString([.. bytes]);
            bytes.Add(one[0]);
        }
        return null;
    }

    /// <summary>What every log line of the gate holds: each formatted message and each structured value, as text.</summary>
    public IEnumerable<string> EveryLoggedText() => WindowsLog.Texts().Concat(ListenerLog.Texts());

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _server.Stop();
        await Dial.DisposeAsync();
    }

    internal sealed record Asked(TcpClient Client, NetworkStream Stream, string? Answer) : IDisposable
    {
        public void Dispose() => Client.Dispose();
    }

    private sealed class HeldSecrets(IReadOnlyList<string> held) : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) => Task.FromResult(held);
    }
}

/// <summary>The test's switch: one policy for every room unless a room has its own; counts its reads; can hold a read open.</summary>
internal sealed class Policies : IEgressPolicySource
{
    private int _reads;

    public EgressPolicy Policy { get; set; } = new(OrgOn: true);
    public Dictionary<RoomId, EgressPolicy> ByRoom { get; } = [];
    public TaskCompletionSource? Hold { get; set; }
    /// <summary>When set, every read fails with it, as a database blip would.</summary>
    public Exception? Fails { get; set; }
    public int Reads => _reads;

    public async Task<EgressPolicy> ReadAsync(OrgId org, RoomId room, CancellationToken ct)
    {
        Interlocked.Increment(ref _reads);
        if (Hold is { } hold) await hold.Task;
        if (Fails is { } fails) throw fails;
        return ByRoom.TryGetValue(room, out var p) ? p : Policy;
    }
}

/// <summary>Answers only the names a test seeds; every other name is not found. Records every lookup.</summary>
internal sealed class StrictResolver : IHostResolver
{
    private readonly ConcurrentDictionary<string, IPAddress[]> _answers = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentQueue<string> Lookups { get; } = new();

    public void Seed(string host, params IPAddress[] addresses) => _answers[host] = addresses;

    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
    {
        Lookups.Enqueue(host);
        return _answers.TryGetValue(host, out var a) ? Task.FromResult(a) : throw new SocketException((int)SocketError.HostNotFound);
    }
}

/// <summary>
/// The gate's dial: <see cref="EgressHarness.Public"/> on 443 reaches a loopback echo upstream, anything else is refused. Records every
/// address it was given. <see cref="Hold"/>, when set, keeps each dial waiting until it completes, whatever the dial's cancellation says.
/// </summary>
internal sealed class LoopbackDial : IAsyncDisposable
{
    private readonly TcpListener _upstream = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private int _closed;
    private long _received;

    public ConcurrentQueue<IPEndPoint> Calls { get; } = new();
    public TaskCompletionSource? Hold { get; set; }
    /// <summary>When true, a dial waits for its own cancellation and throws with it, as a dial obeying a cut would.</summary>
    public bool ObeyCancellation { get; set; }
    /// <summary>Upstream connections the gate closed (the upstream read their end).</summary>
    public int Closed => Volatile.Read(ref _closed);
    public long Received => Interlocked.Read(ref _received);

    public Task StartAsync()
    {
        _upstream.Start();
        _ = EchoAsync();
        return Task.CompletedTask;
    }

    public async ValueTask<Stream> DialAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        Calls.Enqueue(endpoint);
        if (ObeyCancellation) await Task.Delay(Timeout.InfiniteTimeSpan, ct); // throws with the cut's cancellation
        if (Hold is { } hold) await hold.Task;
        if (!endpoint.Equals(new IPEndPoint(EgressHarness.Public, 443))) throw new SocketException((int)SocketError.ConnectionRefused);
        var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)_upstream.LocalEndpoint);
        return client.GetStream();
    }

    private async Task EchoAsync()
    {
        try
        {
            while (true)
            {
                var socket = await _upstream.AcceptSocketAsync(_stop.Token);
                _ = Task.Run(async () =>
                {
                    using var s = new NetworkStream(socket, ownsSocket: true);
                    var buffer = new byte[16 * 1024];
                    try
                    {
                        int n;
                        while ((n = await s.ReadAsync(buffer, _stop.Token)) > 0)
                        {
                            Interlocked.Add(ref _received, n);
                            await s.WriteAsync(buffer.AsMemory(0, n), _stop.Token);
                        }
                    }
                    catch (Exception e) when (e is IOException or OperationCanceledException or SocketException)
                    {
                    }
                    Interlocked.Increment(ref _closed);
                });
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _upstream.Stop();
    }
}

/// <summary>Keeps every line logged: its formatted message and every structured value.</summary>
internal sealed class RecordingLogger<T> : ILogger<T>
{
    public ConcurrentQueue<(LogLevel Level, string Message, IReadOnlyList<string> Values)> Lines { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var values = state is IEnumerable<KeyValuePair<string, object?>> pairs ? pairs.Select(p => $"{p.Key}={p.Value}").ToList() : [];
        if (exception is not null) values.Add(exception.ToString());
        Lines.Enqueue((logLevel, formatter(state, exception), values));
    }

    public IEnumerable<string> Texts() => Lines.SelectMany(l => l.Values.Prepend(l.Message));

    /// <summary>The formatted messages that start with <paramref name="prefix"/>.</summary>
    public List<string> Messages(string prefix = "") => [.. Lines.Select(l => l.Message).Where(m => m.StartsWith(prefix, StringComparison.Ordinal))];
}

/// <summary>Waits for a condition that another thread makes true, polling briefly; fails after ten seconds.</summary>
internal static class Eventually
{
    public static async Task TrueAsync(Func<bool> condition, string what)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"Not true within 10 s: {what}");
            await Task.Delay(10);
        }
    }
}

/// <summary>
/// The broker's upstream in tests: records every request it is given (a header snapshot taken synchronously, before the broker
/// disposes the request) and answers from a queue the test fills. <see cref="HoldCreate"/> parks the broker between its head's
/// validation and the signing step (a cut released there is the pre-sign seam). Nothing real is reached.
/// </summary>
internal sealed class StubGitUpstream : IGitUpstreamTransport
{
    public sealed record Seen(string Method, string Uri, Version Version, HttpVersionPolicy VersionPolicy, IReadOnlyList<string> Headers,
        string? Authorization, long? ContentLength, string? ContentEncoding);

    private readonly object _gate = new();
    private readonly List<Seen> _requests = [];
    private readonly List<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _answers = [];
    private int _next;
    private int _sends;

    /// <summary>Set before the connection starts: <see cref="Create"/> signals this, then blocks on <see cref="HoldCreate"/>.</summary>
    public TaskCompletionSource? Created { get; set; }

    /// <summary>When set, <see cref="Create"/> blocks until it completes (the cut lands while the broker is at the pre-sign seam).</summary>
    public TaskCompletionSource? HoldCreate { get; set; }

    /// <summary>Set before the connection starts: signalled when a send BEGINS, before its request is recorded - the gate for
    /// rows that must park the exchange before the upstream sees any request bytes.</summary>
    public TaskCompletionSource? SendAttempted { get; set; }

    /// <summary>When set, every send blocks on it AFTER <see cref="SendAttempted"/> signals and BEFORE the request is recorded,
    /// so a cut released while the send is parked proves no signed request ever reaches the upstream.</summary>
    public TaskCompletionSource? HoldSend { get; set; }

    public int Sends => Volatile.Read(ref _sends);

    public IReadOnlyList<Seen> Requests { get { lock (_gate) return [.. _requests]; } }

    public void Answer(HttpResponseMessage response) => Answer((_, _) => Task.FromResult(response));

    public void Answer(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer)
    {
        lock (_gate) _answers.Add(answer);
    }

    public HttpMessageHandler Create()
    {
        Created?.TrySetResult();
        if (HoldCreate is { } hold) hold.Task.GetAwaiter().GetResult();
        return new Handler(this);
    }

    private sealed class Handler(StubGitUpstream owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            owner.SendAttempted?.TrySetResult(); // the send began: parked here, before any request byte is recorded
            // Cooperative like any real transport: a cancelled caller aborts the parked send. The
            // gate holds until the test releases it or the caller's cancellation fires.
            if (owner.HoldSend is { } hold) await hold.Task.WaitAsync(cancellationToken);
            Interlocked.Increment(ref owner._sends);
            var headers = request.Headers.SelectMany(h => h.Value.Select(v => $"{h.Key}: {v}"))
                .Concat(request.Content?.Headers.SelectMany(h => h.Value.Select(v => $"{h.Key}: {v}")) ?? [])
                .ToList();
            lock (owner._gate)
                owner._requests.Add(new(request.Method.Method, request.RequestUri!.ToString(), request.Version,
                    request.VersionPolicy, headers, request.Headers.Authorization?.ToString(),
                    request.Content?.Headers.ContentLength, request.Content?.Headers.ContentEncoding?.ToString()));
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer;
            lock (owner._gate)
            {
                if (owner._next >= owner._answers.Count) throw new InvalidOperationException("the test queued no upstream answer");
                answer = owner._answers[owner._next++];
            }
            return await answer(request, cancellationToken);
        }
    }
}

/// <summary>Two connected loopback streams: <see cref="Served"/> is the side a gate or broker serves, <see cref="Peer"/> the test's side.</summary>
internal sealed class LoopbackPair : IDisposable
{
    private readonly TcpClient _served, _peer;

    private LoopbackPair(TcpClient served, TcpClient peer)
    {
        _served = served;
        _peer = peer;
        // Each side owns its socket through its stream: whoever disposes the stream closes the connection for the peer.
        Served = new NetworkStream(served.Client, ownsSocket: true);
        Peer = new NetworkStream(peer.Client, ownsSocket: true);
    }

    public NetworkStream Served { get; }
    public NetworkStream Peer { get; }

    /// <summary>The peer's half of the conversation is done: the served side's reads see an orderly end at once.</summary>
    public void PeerDone() => _peer.Client.Shutdown(SocketShutdown.Send);

    public static async Task<LoopbackPair> StartAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var peer = new TcpClient();
        await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        var served = await listener.AcceptTcpClientAsync();
        listener.Stop();
        return new(served, peer);
    }

    public void Dispose()
    {
        Served.Dispose();
        Peer.Dispose();
        _served.Dispose();
        _peer.Dispose();
    }
}
