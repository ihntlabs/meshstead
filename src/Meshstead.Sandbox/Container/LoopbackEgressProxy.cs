using System.Net;
using System.Net.Sockets;

namespace Meshstead.Sandbox.Container;

/// <summary>
/// Per-workspace loopback TCP listener (<c>127.0.0.1:&lt;ephemeralPort&gt;</c>) that forwards every accepted connection to
/// that workspace's host-enforced Unix egress socket (<see cref="EgressSockets"/>). Gives each workspace a unique
/// <c>HTTP_PROXY</c> / <c>HTTPS_PROXY</c> endpoint without sharing proxy identity across workspaces.
/// </summary>
internal sealed class LoopbackEgressProxy : IAsyncDisposable
{
    private const int BufferBytes = 64 * 1024;
    private readonly string _socketPath;
    private readonly int _maxConnections;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _acceptLoop;
    private int _openConnections;
    private int _disposed;

    public int Port { get; }

    private LoopbackEgressProxy(string socketPath, int maxConnections, TcpListener listener, int port)
    {
        _socketPath = socketPath;
        _maxConnections = maxConnections;
        _listener = listener;
        Port = port;
        _acceptLoop = AcceptLoopAsync();
    }

    public static LoopbackEgressProxy Start(string socketPath, int maxConnections = EgressSockets.MaxOpenPerWorkspace)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(128);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return new LoopbackEgressProxy(socketPath, maxConnections, listener, port);
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptSocketAsync(_stop.Token);
                if (Interlocked.Increment(ref _openConnections) > _maxConnections)
                {
                    Interlocked.Decrement(ref _openConnections);
                    client.Dispose();
                    continue;
                }
                _ = RelayConnectionAsync(client);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Stopped.
        }
    }

    private async Task RelayConnectionAsync(Socket client)
    {
        Socket? upstream = null;
        try
        {
            client.NoDelay = true;
            upstream = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await upstream.ConnectAsync(new UnixDomainSocketEndPoint(_socketPath), _stop.Token);

            var c2u = CopyOneWayAsync(client, upstream, _stop.Token);
            var u2c = CopyOneWayAsync(upstream, client, _stop.Token);
            await Task.WhenAll(c2u, u2c);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
        {
            // Connection closed or stopped.
        }
        finally
        {
            upstream?.Dispose();
            client.Dispose();
            Interlocked.Decrement(ref _openConnections);
        }
    }

    private static async Task CopyOneWayAsync(Socket source, Socket destination, CancellationToken ct)
    {
        var buffer = new byte[BufferBytes];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = await source.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct);
                if (read == 0)
                {
                    try { destination.Shutdown(SocketShutdown.Send); }
                    catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
                    return;
                }
                var sent = 0;
                while (sent < read)
                    sent += await destination.SendAsync(buffer.AsMemory(sent, read - sent), SocketFlags.None, ct);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Peer closed or proxy stopped.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { await _stop.CancelAsync(); } catch (ObjectDisposedException) { }
        try { _listener.Stop(); } catch (SocketException) { }
        try { await _acceptLoop; } catch (Exception) { }
        _stop.Dispose();
    }
}
