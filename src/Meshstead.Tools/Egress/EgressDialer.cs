using System.Collections.Frozen;
using System.Net.Sockets;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Options;

namespace Meshstead.Tools;

/// <summary>
/// How an admitted connection of a workspace reaches its host, for the gate's listener and for a redirect the Git broker follows alike, so
/// both take from one attempt cap per workspace: the dial goes through <see cref="GuardedConnector"/> with no allowed hosts, IPv4 only,
/// and the <see cref="GuardFloor"/>, so the address dialled is exactly the one the floor checked. One per core.
/// </summary>
public sealed class EgressDialer(IHostResolver resolver, GuardFloor floor, EgressDial dial, IOptions<EgressOptions> options, TimeProvider time)
{
    private readonly GuardedConnector _connector = new(resolver, FrozenSet<string>.Empty, dial.OpenAsync, floor, ipv4Only: true);
    private readonly AttemptCap _cap = new(options.Value.AttemptsPerSecond, options.Value.AttemptBurst, time);

    /// <summary>The most connections of one workspace dialling or open.</summary>
    public int MaxOpen => options.Value.MaxOpenPerWorkspace;

    /// <summary>The longest one dial takes, in seconds.</summary>
    public int ConnectSeconds => options.Value.ConnectSeconds;

    /// <summary>True, taking one attempt, when workspace <paramref name="key"/> has one left (<see cref="AttemptCap"/>).</summary>
    public bool TryTake(string key) => _cap.TryTake(key);

    /// <summary>
    /// Dials <paramref name="host"/> for <paramref name="connection"/>, which the gate has let through (<see cref="EgressConnection.Admit"/>),
    /// through the connector and checks again: the upstream and <see cref="EgressAnswer.Ok"/>, or no upstream and the refusal (the
    /// upstream, if the dial got one, is closed). The dial stops early when the connection is cut, and its time is
    /// <see cref="EgressOptions.ConnectSeconds"/>.
    /// </summary>
    public async Task<(Stream? Upstream, EgressAnswer Answer)> DialAsync(EgressConnection connection, string host, int port, CancellationToken stopping)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(ConnectSeconds), time);
        using var dial = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, connection.Cut, stopping);
        Stream upstream;
        try
        {
            upstream = connection.ApprovedDestination is { } approved
                ? await _connector.ConnectListedAsync(host, port, approved, dial.Token)
                : await _connector.ConnectAsync(host, port, dial.Token, allowIpv6: connection.IsListedDestination);
        }
        catch (Exception e) when (!stopping.IsCancellationRequested)
        {
            // The dial failed, its own cancellation (the connection's cut, its token is linked, or its time limit) included:
            // Refuse records it either way - the cut's own answer when the connection was cut (GitUnavailable for a revoked
            // Git connection, Off for the switch), the failure otherwise - so a dialling cut is never lost.
            return (null, Decided(() => connection.Refuse(DialRefusal(e))));
        }
        var answer = Decided(connection.Open);
        if (answer.Refused is null) return (upstream, answer);
        await upstream.DisposeAsync();
        return (null, answer);
    }

    // A connection that ended while it dialled (a redirect's hop that was given up on) has had its answer: there is nothing left to open.
    private static EgressAnswer Decided(Func<EgressAnswer> step)
    {
        try
        {
            return step();
        }
        catch (InvalidOperationException)
        {
            return EgressAnswer.No(EgressRefusal.NoCommand);
        }
    }

    private EgressAnswer DialRefusal(Exception e) => e switch
    {
        FetchRefusedException { Reason: FetchRefusal.Local } => EgressAnswer.No(EgressRefusal.Local),
        FetchRefusedException { Reason: FetchRefusal.IPv6 } => EgressAnswer.No(EgressRefusal.IPv6),
        FetchRefusedException { Reason: FetchRefusal.NoAddress } => EgressAnswer.No(EgressRefusal.NoAddress),
        // A name the resolver could not answer, or one it would not look up (the host rule is a character set, not a grammar).
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData } or ArgumentException => EgressAnswer.No(EgressRefusal.NoAddress),
        _ => EgressAnswer.No(EgressRefusal.Unreachable, ConnectSeconds),
    };
}
