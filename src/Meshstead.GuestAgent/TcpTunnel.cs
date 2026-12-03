using System.Net;
using System.Net.Sockets;
using Meshstead.GuestProtocol;

namespace Meshstead.GuestAgent;

/// <summary>
/// Relays one host <see cref="FrameType.TcpConnect"/> connection to a loopback TCP server inside the guest, after
/// validating the port and enforcing a concurrency cap separate from <see cref="Admission.DefaultMax"/> so preview
/// traffic cannot starve command execution.
/// </summary>
public static class TcpTunnel
{
    public const int MaxConcurrent = 64;
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);
    private const int BufferBytes = 16 * 1024;

    private static readonly SemaphoreSlim DefaultCap = new(MaxConcurrent, MaxConcurrent);

    public static bool IsAllowedPort(ushort port) => port != 0 && port != Forwarder.Port;

    public static async Task RunAsync(
        Stream vsock,
        ushort port,
        SemaphoreSlim? cap = null,
        Func<ushort, CancellationToken, Task<Stream?>>? dial = null,
        Func<FrameType, ReadOnlyMemory<byte>, Task>? sendError = null)
    {
        Task Reply(FrameType type, ReadOnlyMemory<byte> payload) =>
            FrameCodec.WriteAsync(vsock, Sender.Guest, type, payload, CancellationToken.None).AsTask();

        var send = sendError ?? Reply;
        if (!IsAllowedPort(port))
        {
            await send(FrameType.Error, FrameCodec.Int((int)GuestError.PortRefused));
            return;
        }

        var limiter = cap ?? DefaultCap;
        if (!await limiter.WaitAsync(0))
        {
            await send(FrameType.Error, FrameCodec.Int((int)GuestError.ConnectFailed));
            return;
        }

        try
        {
            using var connectTimeout = new CancellationTokenSource(ConnectTimeout);
            Stream? target;
            try
            {
                target = await (dial ?? DialLoopbackAsync)(port, connectTimeout.Token);
            }
            catch (Exception e) when (e is SocketException or IOException or OperationCanceledException)
            {
                target = null;
            }

            if (target is null)
            {
                await send(FrameType.Error, FrameCodec.Int((int)GuestError.ConnectFailed));
                return;
            }

            await using (target)
            {
                await send(FrameType.TcpConnected, ReadOnlyMemory<byte>.Empty);
                await RelayAsync(vsock, target);
            }
        }
        finally
        {
            limiter.Release();
        }
    }

    internal static async Task<Stream?> DialLoopbackAsync(ushort port, CancellationToken ct)
    {
        try
        {
            return await ConnectAsync(IPAddress.Loopback, port, ct);
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionRefused or SocketError.AddressFamilyNotSupported)
        {
            return await ConnectAsync(IPAddress.IPv6Loopback, port, ct);
        }
    }

    private static async Task<NetworkStream> ConnectAsync(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task RelayAsync(Stream vsock, Stream target)
    {
        using var faulted = new CancellationTokenSource();
        var toTarget = PumpAsync(vsock, target, faulted);
        var toVsock = PumpAsync(target, vsock, faulted);
        await Task.WhenAll(toTarget, toVsock);
    }

    private static async Task PumpAsync(Stream from, Stream to, CancellationTokenSource faulted)
    {
        var buffer = new byte[BufferBytes];
        try
        {
            int n;
            while ((n = await from.ReadAsync(buffer, faulted.Token)) > 0)
                await to.WriteAsync(buffer.AsMemory(0, n), faulted.Token);
            ShutdownWrite(to);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            await faulted.CancelAsync();
        }
    }

    private static void ShutdownWrite(Stream stream)
    {
        try
        {
            if (stream is FdStream fd) fd.ShutWrite();
            else if (stream is NetworkStream ns) ns.Socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
        }
    }
}
