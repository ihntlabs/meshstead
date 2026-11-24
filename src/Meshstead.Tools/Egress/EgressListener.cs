using System.Collections.Frozen;
using System.Net;
using System.Net.Sockets;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools.Git;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshstead.Tools;

/// <summary>
/// How the gate opens a TCP connection to an address its connector has just checked: <see cref="GuardedConnector.DialAsync"/> in
/// production. A test host replaces it so that nothing reaches the network.
/// </summary>
public sealed class EgressDial(Func<IPEndPoint, CancellationToken, ValueTask<Stream>> open)
{
    public static EgressDial Tcp { get; } = new(GuardedConnector.DialAsync);

    public ValueTask<Stream> OpenAsync(IPEndPoint endpoint, CancellationToken ct) => open(endpoint, ct);
}

/// <summary>
/// The core's side of the sandbox-to-core egress socket: a TCP listener on every address at <see cref="EgressOptions.Port"/>, reached
/// only over the compose <c>sandbox</c> network (the port is not published). For each connection:
/// <list type="number">
/// <item>one from an address that is not the sandbox service's (<see cref="EgressPeers"/>) is closed at once, unread and unanswered, before
/// it takes a waiting place, so nothing else on the networks the core sits on, or on the machine, can fill those places;</item>
/// <item>it reads one preamble line, at most <see cref="EgressWire.MaxPreambleBytes"/> bytes within <see cref="EgressOptions.PreambleSeconds"/>,
/// with at most <see cref="EgressOptions.MaxWaitingPreambles"/> connections waiting at once, and the wire checks its token in fixed time and
/// its key's shape; a wrong token, a bad line or one connection too many is closed with no answer, and counted;</item>
/// <item>it registers the connection with its key's windows (the key of the socket it arrived on, which the service wrote), takes one
/// attempt from the key's <see cref="AttemptCap"/>, and decides (<see cref="EgressDecision.Decide"/>) before anything is looked up;</item>
/// <item>it dials through <see cref="GuardedConnector"/> with no allowed hosts, IPv4 only, and the <see cref="GuardFloor"/>, so the address
/// dialled is exactly the one the floor checked;</item>
/// <item>it checks again that the connection was not cut and its windows still allow it, then answers <c>OK</c> and relays
/// (<see cref="EgressRelay"/>), or answers <c>NO &lt;code&gt;</c> and closes;</item>
/// <item>one admitted plain-http request to a registered Git provider's host is not dialled but brokered
/// (<see cref="GitHttpBroker"/>): the transport-level <c>OK</c> releases the head the sandbox is holding, and the broker reads,
/// checks, opens, signs, and relays exactly one smart-HTTP request.</item>
/// </list>
/// Nothing it logs holds a host it was not allowed to keep, a byte of content, or the token.
/// </summary>
public sealed class EgressListener : BackgroundService
{
    private static readonly IReadOnlySet<string> NoAllowedHosts = FrozenSet<string>.Empty;
    private static readonly TimeSpan LogEvery = TimeSpan.FromMinutes(1);

    private readonly EgressWindows _windows;
    private readonly EgressPeers _peers;
    private readonly GuardedConnector _connector;
    private readonly GitHttpBroker _git;
    private readonly EgressOptions _options;
    private readonly AttemptCap _cap;
    private readonly TimeProvider _time;
    private readonly ILogger<EgressListener> _log;
    private readonly object _unreadableGate = new();
    private int _unreadable;
    private int _waiting;

    /// <summary>Connections accepted and still sending their preamble (for the tests of the cap).</summary>
    internal int WaitingPreambles => Volatile.Read(ref _waiting);
    private DateTimeOffset? _unreadableLoggedAt;

    public EgressListener(EgressWindows windows, EgressPeers peers, IHostResolver resolver, GuardFloor floor, EgressDial dial,
        IOptions<EgressOptions> options, TimeProvider time, ILogger<EgressListener> logger, GitHttpBroker git)
    {
        _windows = windows;
        _peers = peers;
        _options = options.Value;
        _time = time;
        _log = logger;
        _git = git;
        _connector = new GuardedConnector(resolver, NoAllowedHosts, dial.OpenAsync, floor, ipv4Only: true);
        _cap = new AttemptCap(_options.AttemptsPerSecond, _options.AttemptBurst, time);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var listener = new TcpListener(IPAddress.Any, _options.Port);
        listener.Start();
        _log.LogInformation("Egress gate listening on port {Port}", _options.Port);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                Socket socket;
                try
                {
                    socket = await listener.AcceptSocketAsync(stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                _ = ServeAsync(socket, stoppingToken);
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>One connection from the sandbox service, from its preamble to its end. Never throws; owns <paramref name="socket"/>.</summary>
    public async Task ServeAsync(Socket socket, CancellationToken stopping)
    {
        try
        {
            socket.NoDelay = true;
            await using var client = new NetworkStream(socket, ownsSocket: true);
            // Only the sandbox service is served: anything else is closed before it holds a place or a byte of it is read.
            if (socket.RemoteEndPoint is not IPEndPoint from || !await _peers.AllowsAsync(from.Address, stopping))
            {
                CountUnreadable();
                return;
            }
            // Before any token is checked, only so many connections may be waiting on their preamble: one more is closed with no answer.
            if (Interlocked.Increment(ref _waiting) > _options.MaxWaitingPreambles)
            {
                Interlocked.Decrement(ref _waiting);
                CountUnreadable();
                return;
            }
            byte[]? line;
            try
            {
                line = await ReadPreambleAsync(client, stopping);
            }
            finally
            {
                Interlocked.Decrement(ref _waiting);
            }
            if (line is null || !EgressWire.TryParsePreamble(line, _options.Token ?? "", out var preamble))
            {
                CountUnreadable();
                return;
            }

            using var connection = _windows.Register(preamble.Key);
            var verdict = connection.Admit(preamble.Kind, preamble.Host, preamble.Port, overRate: !_cap.TryTake(preamble.Key),
                _options.MaxOpenPerWorkspace);
            if (verdict is not null)
            {
                await AnswerAsync(client, verdict, stopping);
                return;
            }

            // A plain-http request to a registered Git provider's host that the lease intersection admitted is brokered, not
            // dialled: the transport-level OK releases the request head the sandbox is holding (validating before it would
            // deadlock, since the sandbox waits for the answer before forwarding the head), and the broker reads, checks, opens,
            // signs, and relays one smart-HTTP request. The OK means admitted, not validated, signed, or reached. CONNECT and
            // everything else keep the dial/answer/relay path below, byte for byte.
            if (connection.Git is not null)
            {
                await AnswerAsync(client, EgressAnswer.Ok, stopping);
                await _git.ServeAsync(client, connection, TimeSpan.FromSeconds(_options.IdleSeconds), stopping);
                return;
            }

            var (upstream, answer) = await DialAsync(connection, preamble, stopping);
            await using (upstream)
            {
                await AnswerAsync(client, answer, stopping);
                if (upstream is null) return;
                var end = await EgressRelay.RunAsync(client, upstream, connection, TimeSpan.FromSeconds(_options.IdleSeconds), _time, stopping);
                connection.Ended(end);
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The sandbox service or the upstream went away, or the core is stopping: nothing to answer.
        }
        catch (Exception e)
        {
            // The type only: a message could name the host, which may carry a secret.
            _log.LogWarning("Egress connection failed: {Error}", e.GetType().Name);
        }
    }

    /// <summary>
    /// Dials through the connector and checks again: the upstream and <see cref="EgressAnswer.Ok"/>, or no upstream and the refusal (the
    /// upstream, if the dial got one, is closed). The dial stops early when the connection is cut, and its time is
    /// <see cref="EgressOptions.ConnectSeconds"/>.
    /// </summary>
    private async Task<(Stream? Upstream, EgressAnswer Answer)> DialAsync(EgressConnection connection, EgressPreamble preamble, CancellationToken stopping)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_options.ConnectSeconds), _time);
        using var dial = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, connection.Cut, stopping);
        Stream upstream;
        try
        {
            upstream = await _connector.ConnectAsync(preamble.Host, preamble.Port, dial.Token);
        }
        catch (Exception e) when (!stopping.IsCancellationRequested)
        {
            // The dial failed, its own cancellation (the connection's cut, its token is linked, or its time limit) included:
            // Refuse records it either way - the cut's own answer when the connection was cut (GitUnavailable for a revoked
            // Git connection, Off for the switch), the failure otherwise - so a dialling cut is never lost.
            return (null, connection.Refuse(DialRefusal(e)));
        }
        var answer = connection.Open();
        if (answer.Refused is null) return (upstream, answer);
        await upstream.DisposeAsync();
        return (null, answer);
    }

    private EgressAnswer DialRefusal(Exception e) => e switch
    {
        FetchRefusedException { Reason: FetchRefusal.Local } => EgressAnswer.No(EgressRefusal.Local),
        FetchRefusedException { Reason: FetchRefusal.IPv6 } => EgressAnswer.No(EgressRefusal.IPv6),
        FetchRefusedException { Reason: FetchRefusal.NoAddress } => EgressAnswer.No(EgressRefusal.NoAddress),
        // A name the resolver could not answer, or one it would not look up (the host rule is a character set, not a grammar).
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData } or ArgumentException => EgressAnswer.No(EgressRefusal.NoAddress),
        _ => EgressAnswer.No(EgressRefusal.Unreachable, _options.ConnectSeconds),
    };

    private static async Task AnswerAsync(Stream client, EgressAnswer answer, CancellationToken ct) =>
        await client.WriteAsync(EgressWire.FormatAnswer(answer), ct);

    /// <summary>
    /// The preamble's bytes up to and including its <c>\n</c>, read one byte at a time so that nothing after it is taken from the tunnel;
    /// null when it is longer than <see cref="EgressWire.MaxPreambleBytes"/>, ends early, or is not done in time.
    /// </summary>
    private async Task<byte[]?> ReadPreambleAsync(Stream client, CancellationToken stopping)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_options.PreambleSeconds), _time);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, stopping);
        var buffer = new byte[EgressWire.MaxPreambleBytes];
        try
        {
            for (var n = 0; n < buffer.Length; n++)
            {
                if (await client.ReadAsync(buffer.AsMemory(n, 1), read.Token) == 0) return null;
                if (buffer[n] == (byte)'\n') return buffer[..(n + 1)];
            }
            return null;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !stopping.IsCancellationRequested)
        {
            return null;
        }
    }

    private void CountUnreadable()
    {
        int count;
        lock (_unreadableGate)
        {
            _unreadable++;
            var now = _time.GetUtcNow();
            if (_unreadableLoggedAt is { } at && now - at < LogEvery) return;
            count = _unreadable;
            _unreadable = 0;
            _unreadableLoggedAt = now;
        }
        _log.LogInformation("Egress refused {Count} connections before a preamble was read: not from the sandbox service, a bad line, a wrong token, or too many waiting", count);
    }
}
