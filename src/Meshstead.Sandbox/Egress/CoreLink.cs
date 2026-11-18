using System.Net.Sockets;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// The service's half of the egress wire: it opens TCP to the core's egress listener (<see cref="SandboxSettings.EgressCore"/>), writes one
/// preamble (<see cref="EgressWire.TryFormatPreamble"/>) with the egress token and the key of the socket the connection arrived on, and reads
/// the core's answer line, at most <see cref="EgressWire.MaxAnswerBytes"/> bytes one at a time, so that no byte of the tunnel behind it is
/// taken. The whole exchange has <see cref="AnswerSeconds"/>. The token is written to the core and nowhere else.
/// </summary>
internal sealed class CoreLink(string host, int port, string token, TimeProvider time)
{
    /// <summary>How long the core has to accept, read the preamble, decide and dial (its own dial has 10 s); the figure of a 502.</summary>
    public const int AnswerSeconds = 15;

    /// <summary>
    /// The core's answer and, on <c>OK</c>, the open connection to it (the caller owns it); null when the core could not be reached, closed
    /// with no answer, answered something else, or took longer than <see cref="AnswerSeconds"/>. False when the preamble cannot be framed
    /// (a host the wire refuses).
    /// </summary>
    public async Task<(bool Framed, EgressAnswer? Answer, NetworkStream? Core)> AskAsync(EgressPreamble preamble, CancellationToken ct)
    {
        if (!EgressWire.TryFormatPreamble(preamble, token, out var line)) return (false, null, null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(AnswerSeconds), time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, ct);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(host, port, both.Token);
            var core = new NetworkStream(socket, ownsSocket: true);
            await core.WriteAsync(line, both.Token);
            var answer = await ReadAnswerAsync(core, both.Token);
            if (answer is { Refused: null }) return (true, answer, core);
            socket.Dispose();
            return (true, answer, null);
        }
        catch (Exception e) when (e is SocketException or IOException or OperationCanceledException or ObjectDisposedException
                                      && !ct.IsCancellationRequested)
        {
            socket.Dispose();
            return (true, null, null);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<EgressAnswer?> ReadAnswerAsync(NetworkStream core, CancellationToken ct)
    {
        var buffer = new byte[EgressWire.MaxAnswerBytes];
        for (var n = 0; n < buffer.Length; n++)
        {
            if (await core.ReadAsync(buffer.AsMemory(n, 1), ct) == 0) return null;
            if (buffer[n] == (byte)'\n') return EgressWire.TryParseAnswer(buffer.AsSpan(0, n + 1), out var answer) ? answer : null;
        }
        return null;
    }
}
