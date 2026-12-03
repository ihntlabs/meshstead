using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Meshstead.GuestProtocol;
using Meshstead.Sandbox.Abstractions;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>What the first Hello of a boot got: the agent bound to this secret, or an agent already bound to another.</summary>
public abstract record HelloResult
{
    private HelloResult() { }

    /// <summary>The agent is bound to the caller's secret and said this.</summary>
    public sealed record Bound(GuestHello Hello) : HelloResult;

    /// <summary>Something else bound the agent first: the VM is not the caller's to drive, and must be killed.</summary>
    public sealed record AlreadyBound : HelloResult;
}

/// <summary>
/// The host's side of the guest protocol, through cloud-hypervisor's hybrid vsock socket (<c>sock/v</c>): connect, write
/// <c>CONNECT 600\n</c>, read CH's <c>OK …\n</c> (at most <see cref="GuestLimits.ConnectReplyBytes"/> bytes), then frames. One
/// connection per request. Every frame the guest sends is held to the guest's limits before its payload is read
/// (<see cref="FrameCodec"/>), every read is under the caller's token, and a frame outside the protocol ends the request as lost
/// and closes the connection: nothing a guest says is trusted beyond its own machine.
/// </summary>
public static class GuestClient
{
    /// <summary>
    /// How long the first Hello waits between tries while the guest boots. Short: the agent accepts only a Hello with the boot's
    /// secret (which nothing else has), so there is no race to win, but the sandbox should not add its own wait to a wake.
    /// </summary>
    private static readonly TimeSpan HelloRetry = TimeSpan.FromMilliseconds(5);

    /// <summary>
    /// The first Hello of a boot: retried until the agent listens (cloud-hypervisor closes a <c>CONNECT</c> to a port nobody in the
    /// guest listens on), then answered either way. <see cref="HelloResult.AlreadyBound"/> means another Hello with this boot's
    /// secret came first: a compromise of the machine (<see cref="GuestAlreadyBoundException"/>). An agent that closes without an
    /// answer has a different secret (not this boot's guest) and is an error. Throws on a reply outside the protocol, and when
    /// <paramref name="ct"/> ends first.
    /// </summary>
    public static Task<HelloResult> HelloAsync(string sockPath, BootSecret secret, CancellationToken ct) =>
        HelloAsync(t => ConnectAsync(sockPath, GuestPorts.Agent, t), secret, ct);

    /// <summary>As <see cref="HelloAsync(string, BootSecret, CancellationToken)"/>, each try's connection (its handshake done) made by <paramref name="connect"/>.</summary>
    public static async Task<HelloResult> HelloAsync(Func<CancellationToken, Task<Stream>> connect, BootSecret secret, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Stream stream;
            try
            {
                stream = await connect(ct);
            }
            catch (Exception e) when (e is SocketException or IOException && e is not GuestProtocolException)
            {
                await Task.Delay(HelloRetry, ct);
                continue;
            }
            await using (stream)
            {
                await FrameCodec.WriteAsync(stream, Sender.Host, FrameType.Hello, secret.Bytes, ct);
                var reply = await FrameCodec.ReadAsync(stream, Sender.Guest, ct)
                    ?? throw new GuestProtocolException("The guest agent closed the connection without answering the Hello.");
                return reply.Type switch
                {
                    FrameType.Hello => new HelloResult.Bound(GuestHello.Decode(reply.Payload)),
                    FrameType.Error when reply.Int == (int)GuestError.AlreadyBound => new HelloResult.AlreadyBound(),
                    _ => throw new GuestProtocolException($"The guest agent answered the Hello with {reply.Type}."),
                };
            }
        }
    }

    /// <summary>
    /// Phase one of an exec, under the request's budget: connect, the <c>CONNECT</c> handshake and <see cref="FrameType.Auth"/>
    /// with the boot's secret. Nothing runs until <see cref="IPendingExec.StartAsync"/> sends the <see cref="FrameType.Exec"/>,
    /// which must happen within 30 s of this call: the agent closes an authenticated connection that sends no Exec by then.
    /// <paramref name="cwd"/>: the command's folder; by default <c>/workspace</c> for the agent and <c>/</c> for root.
    /// </summary>
    public static Task<IPendingExec> PrepareExecAsync(string sockPath, BootSecret secret, ExecUser user, IReadOnlyList<string> argv,
        IReadOnlyList<string> env, CancellationToken ct, string? cwd = null) =>
        PrepareExecAsync(t => ConnectAsync(sockPath, GuestPorts.Agent, t), secret, user, argv, env, ct, cwd);

    /// <summary>As <see cref="PrepareExecAsync(string, BootSecret, ExecUser, IReadOnlyList{string}, IReadOnlyList{string}, CancellationToken, string?)"/>, the connection (its handshake done) made by <paramref name="connect"/>.</summary>
    public static async Task<IPendingExec> PrepareExecAsync(Func<CancellationToken, Task<Stream>> connect, BootSecret secret, ExecUser user,
        IReadOnlyList<string> argv, IReadOnlyList<string> env, CancellationToken ct, string? cwd = null)
    {
        var request = new ExecRequest(argv, user == ExecUser.Root ? ExecRequest.RootUser : ExecRequest.AgentUser, env,
            cwd ?? (user == ExecUser.Root ? "/" : "/workspace"));
        if (!request.IsValid()) throw new ArgumentException("Not a valid command for the guest.");
        var payload = request.Encode();
        if (payload.Length > GuestLimits.ExecBytes) throw new ArgumentException("The command is larger than the guest takes.");
        var stream = await connect(ct);
        try
        {
            await FrameCodec.WriteAsync(stream, Sender.Host, FrameType.Auth, secret.Bytes, ct);
            return new PendingExec(stream, payload);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    /// <summary>Opens a raw bidirectional TCP tunnel through the guest agent to loopback <paramref name="port"/> inside the guest.</summary>
    public static Task<Stream> ConnectTcpAsync(string sockPath, BootSecret secret, int port, CancellationToken ct) =>
        ConnectTcpAsync(t => ConnectAsync(sockPath, GuestPorts.Agent, t), secret, port, ct);

    /// <summary>As <see cref="ConnectTcpAsync(string, BootSecret, int, CancellationToken)"/>, the connection (its handshake done) made by <paramref name="connect"/>.</summary>
    public static async Task<Stream> ConnectTcpAsync(Func<CancellationToken, Task<Stream>> connect, BootSecret secret, int port, CancellationToken ct)
    {
        if (port is < 1 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(port), "That port cannot be previewed.");
        var stream = await connect(ct);
        try
        {
            await FrameCodec.WriteAsync(stream, Sender.Host, FrameType.Auth, secret.Bytes, ct);
            await FrameCodec.WriteAsync(stream, Sender.Host, FrameType.TcpConnect, FrameCodec.Port((ushort)port), ct);
            var reply = await FrameCodec.ReadAsync(stream, Sender.Guest, ct)
                ?? throw new SandboxTcpConnectException("The guest agent closed the connection before answering.");
            switch (reply.Type)
            {
                case FrameType.TcpConnected:
                    return stream;
                case FrameType.Error when reply.Int == (int)GuestError.PortRefused:
                    throw new ArgumentOutOfRangeException(nameof(port), "That port cannot be previewed.");
                case FrameType.Error when reply.Int == (int)GuestError.ConnectFailed:
                    throw new SandboxTcpConnectException("Nothing is listening on that port.");
                default:
                    throw new GuestProtocolException($"The guest agent answered TcpConnect with {reply.Type}.");
            }
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    /// <summary>One connection to the guest's <paramref name="port"/> through cloud-hypervisor's socket, its handshake done.</summary>
    internal static async Task<Stream> ConnectAsync(string sockPath, uint port, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(sockPath), ct);
            var stream = new NetworkStream(socket, ownsSocket: true);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {port}\n"), ct);
            await ReadConnectReplyAsync(stream, ct);
            return stream;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>CH's <c>OK &lt;port&gt;\n</c>, read a byte at a time so nothing after it is consumed, bounded to 32 bytes.</summary>
    private static async Task ReadConnectReplyAsync(Stream stream, CancellationToken ct)
    {
        var line = new byte[GuestLimits.ConnectReplyBytes];
        for (var i = 0; i < line.Length; i++)
        {
            if (await stream.ReadAsync(line.AsMemory(i, 1), ct) == 0)
                throw new IOException("Nothing in the guest listens on that port.");
            if (line[i] != (byte)'\n') continue;
            if (i < 3 || line[0] != (byte)'O' || line[1] != (byte)'K' || line[2] != (byte)' ')
                throw new GuestProtocolException("The VMM's reply to CONNECT is not OK.");
            return;
        }
        throw new GuestProtocolException("The VMM's reply to CONNECT is longer than 32 bytes.");
    }

    private sealed class PendingExec(Stream stream, byte[] exec) : IPendingExec
    {
        private bool _started;

        public async Task<IExecSession> StartAsync(CancellationToken deadline)
        {
            _started = true;
            var session = new ExecSession(stream, deadline);
            try
            {
                await session.SendAsync(FrameType.Exec, exec, deadline);
            }
            catch
            {
                await session.DisposeAsync();
                throw;
            }
            session.Begin();
            return session;
        }

        public async ValueTask DisposeAsync()
        {
            if (!_started) await stream.DisposeAsync();
        }
    }

    /// <summary>
    /// A running command: one pump reads the guest's frames under the deadline into a small bounded queue (so a guest that sends
    /// faster than the caller reads is held back, not buffered); anything outside the protocol, an end without
    /// <see cref="FrameType.Exit"/>, or the deadline makes the command lost (<see cref="ExitCodeAsync"/> null) and closes the connection.
    /// </summary>
    private sealed class ExecSession(Stream stream, CancellationToken deadline) : IExecSession
    {
        private readonly Channel<(ExecStream Stream, byte[] Bytes)> _output =
            Channel.CreateBounded<(ExecStream, byte[])>(new BoundedChannelOptions(16) { SingleReader = true, SingleWriter = true });
        private readonly SemaphoreSlim _write = new(1, 1);
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(deadline);
        private Task<int?> _pump = Task.FromResult<int?>(null);
        private (ExecStream Stream, byte[] Bytes, int Offset)? _pending;

        public void Begin() => _pump = Task.Run(PumpAsync);

        private async Task<int?> PumpAsync()
        {
            int? exit = null;
            try
            {
                while (await FrameCodec.ReadAsync(stream, Sender.Guest, _stop.Token) is { } frame)
                {
                    if (frame.Type == FrameType.Stdout) await _output.Writer.WriteAsync((ExecStream.Stdout, frame.Payload), _stop.Token);
                    else if (frame.Type == FrameType.Stderr) await _output.Writer.WriteAsync((ExecStream.Stderr, frame.Payload), _stop.Token);
                    else if (frame.Type == FrameType.Exit) { exit = frame.Int; break; }
                    else break; // Error, or a frame the guest may send but not here (a Hello): lost.
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
            {
                // A guest outside the protocol, a broken connection or the deadline: lost.
            }
            finally
            {
                _output.Writer.TryComplete();
                if (exit is null) await stream.DisposeAsync();
            }
            return exit;
        }

        public async ValueTask<ExecRead> ReadAsync(Memory<byte> into, CancellationToken ct)
        {
            if (_pending is null)
            {
                try
                {
                    if (!await _output.Reader.WaitToReadAsync(ct)) return new ExecRead(ExecStream.End, 0);
                }
                catch (ChannelClosedException) { return new ExecRead(ExecStream.End, 0); }
                if (!_output.Reader.TryRead(out var next)) return new ExecRead(ExecStream.End, 0);
                _pending = (next.Stream, next.Bytes, 0);
            }
            var (which, bytes, offset) = _pending.Value;
            var n = Math.Min(into.Length, bytes.Length - offset);
            bytes.AsMemory(offset, n).CopyTo(into);
            _pending = offset + n < bytes.Length ? (which, bytes, offset + n) : null;
            return new ExecRead(which, n);
        }

        public async ValueTask WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            for (var offset = 0; offset < data.Length; offset += GuestLimits.StdinBytes)
                await SendAsync(FrameType.Stdin, data.Slice(offset, Math.Min(GuestLimits.StdinBytes, data.Length - offset)), ct);
        }

        public async ValueTask CloseStdinAsync(CancellationToken ct) => await SendAsync(FrameType.StdinEnd, ReadOnlyMemory<byte>.Empty, ct);

        public async Task<int?> ExitCodeAsync(CancellationToken ct) => await _pump.WaitAsync(ct);

        internal async Task SendAsync(FrameType type, ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            await _write.WaitAsync(ct);
            try { await FrameCodec.WriteAsync(stream, Sender.Host, type, payload, ct); }
            finally { _write.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await stream.DisposeAsync();
            try { await _pump; } catch (Exception e) when (e is OperationCanceledException) { }
            _stop.Dispose();
        }
    }
}
