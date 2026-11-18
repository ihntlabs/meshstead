using System.Buffers;
using System.Net.Sockets;

namespace Meshstead.Tools;

/// <summary>
/// Copies an allowed connection's bytes both ways, <see cref="BufferBytes"/> at a time each way, counting them into the connection's
/// windows as they pass. It reads nothing in them (TLS is end to end). One side's end is passed on as a half-close and the other way keeps
/// flowing; the relay ends when both ways have ended, either side fails, the connection is cut, or no byte moved either way for the idle
/// limit.
/// </summary>
public static class EgressRelay
{
    public const int BufferBytes = 64 * 1024;

    /// <summary>Relays until it ends, and says why: the cut's own reason, <see cref="EgressEnd.Idle"/>, or <see cref="EgressEnd.Closed"/>.</summary>
    public static async Task<EgressEnd> RunAsync(Stream workspace, Stream upstream, EgressConnection connection, TimeSpan idle, TimeProvider time,
        CancellationToken stopping)
    {
        using var quiet = new CancellationTokenSource(idle, time);
        using var stop = new CancellationTokenSource();
        using var any = CancellationTokenSource.CreateLinkedTokenSource(quiet.Token, connection.Cut, stopping, stop.Token);
        var up = Pump(workspace, upstream, toUpstream: true);
        var down = Pump(upstream, workspace, toUpstream: false);

        var first = await Task.WhenAny(up, down);
        if (first.IsCompletedSuccessfully)
            await Task.WhenAny(first == up ? down : up);
        var end = connection.Cut.IsCancellationRequested ? connection.End ?? EgressEnd.Closed
            : quiet.IsCancellationRequested ? EgressEnd.Idle
            : EgressEnd.Closed;
        stop.Cancel();
        try
        {
            await Task.WhenAll(up, down);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // A way that ended by a failure or the stop above: the end is already known.
        }
        return end;

        async Task Pump(Stream from, Stream to, bool toUpstream)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
            try
            {
                while (true)
                {
                    var n = await from.ReadAsync(buffer.AsMemory(0, BufferBytes), any.Token);
                    if (n == 0)
                    {
                        HalfClose(to);
                        return;
                    }
                    await to.WriteAsync(buffer.AsMemory(0, n), any.Token);
                    quiet.CancelAfter(idle);
                    if (toUpstream) connection.Moved(n, 0);
                    else connection.Moved(0, n);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private static void HalfClose(Stream to)
    {
        if (to is not NetworkStream network) return;
        try
        {
            network.Socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // The other side is already gone; the other way ends on its own.
        }
    }
}
