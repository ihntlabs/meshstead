using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Channels;
using Meshstead.Sandbox.Protocol;
using Meshstead.Sandbox.Tests.Api;
using Meshstead.TestSupport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.Tests.Egress;

/// <summary>
/// The service's egress sockets in a folder of their own, with a fake core: a loopback listener that records every preamble line and
/// answers as the test says. A workspace is the test, connecting to a key's socket.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed class EgressRig : IAsyncDisposable
{
    public static readonly string KeyA = WorkspaceKey.ForPerson(Guid.Parse("0a000000-0000-0000-0000-000000000001"), "helper");
    /// <summary>A shared room's workspace, so every row that uses both keys covers a person's socket and a room's.</summary>
    public static readonly string KeyB = WorkspaceKey.ForRoom(Guid.Parse("0e000000-0000-0000-0000-000000000002"));

    private EgressRig(string folder, ManualTime time, FakeCore core, string? coreAddress, string onHost)
    {
        Folder = folder;
        Time = time;
        Core = core;
        var settings = new SandboxSettings
        {
            EgressDirectory = folder,
            EgressToken = SandboxEgressArgs.Token,
            EgressCore = coreAddress ?? core.Address,
        };
        Sockets = new EgressSockets(Options.Create(settings), new ContainerEgressPlacement(settings, new ContainerSettings { EgressDirectoryOnHost = onHost }), time, Log);
    }

    public string Folder { get; }
    public ManualTime Time { get; }
    public FakeCore Core { get; }
    public RecordingLog Log { get; } = new();
    public EgressSockets Sockets { get; }

    /// <summary>
    /// A started rig. <paramref name="folder"/> is the egress folder (a new one under <c>/tmp</c> when null; it need not exist);
    /// <paramref name="coreAddress"/> replaces the fake core's address (one nothing listens on, say).
    /// </summary>
    public static async Task<EgressRig> StartAsync(string? folder = null, string? coreAddress = null, string onHost = "/srv/egress")
    {
        var core = await FakeCore.StartAsync();
        var rig = new EgressRig(folder ?? SandboxEgressArgs.NewFolder(), new ManualTime(), core, coreAddress, onHost);
        await rig.Sockets.StartAsync(default);
        return rig;
    }

    public async Task<Workspace> ConnectAsync(string key)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(Sockets.SocketPath(key)));
        return new Workspace(socket);
    }

    /// <summary>
    /// Connects to <paramref name="key"/>'s socket and writes <paramref name="head"/>. A write the service's end already refused (it answered
    /// and closed first) is not a failure here: the workspace is returned so its answer can still be read.
    /// </summary>
    public async Task<Workspace> SendAsync(string key, string head)
    {
        var workspace = await ConnectAsync(key);
        try
        {
            await workspace.Stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        }
        catch (IOException e) when (e.InnerException is SocketException
                                    {
                                        SocketErrorCode: SocketError.Shutdown or SocketError.ConnectionReset or SocketError.ConnectionAborted
                                    } || e.InnerException is SocketException { NativeErrorCode: 32 })
        {
            // EPIPE (32): the service closed before this write.
        }
        return workspace;
    }

    public static string Connect(string authority = "pypi.test:443", string headers = "") =>
        $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n{headers}\r\n";

    public async ValueTask DisposeAsync()
    {
        await Sockets.DisposeAsync();
        await Core.DisposeAsync();
        if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true);
    }

    /// <summary>A workspace's end of a connection to its socket.</summary>
    internal sealed class Workspace(Socket socket) : IDisposable
    {
        public Socket Socket { get; } = socket;
        public NetworkStream Stream { get; } = new(socket, ownsSocket: true);

        /// <summary>
        /// Every byte until the service closes, ten seconds at most. A refusal written before the request was read ends in a reset rather than
        /// an end (a unix socket closed with bytes still unread resets its peer), but only after every byte written before it has been read.
        /// </summary>
        public Task<byte[]> ReadToEndAsync() => ReadAllAsync(Stream);

        /// <summary>Every byte until a clean end (a reset fails), ten seconds at most.</summary>
        public async Task<byte[]> ReadToCleanEndAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var all = new MemoryStream();
            await Stream.CopyToAsync(all, timeout.Token);
            return all.ToArray();
        }

        /// <summary>Exactly <paramref name="count"/> bytes, ten seconds at most.</summary>
        public Task<byte[]> ReadAsync(int count) => ReadExactlyAsync(Stream, count);

        public void Dispose() => Stream.Dispose();
    }

    public static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var all = new MemoryStream();
        var buffer = new byte[64 * 1024];
        try
        {
            int n;
            while ((n = await stream.ReadAsync(buffer, timeout.Token)) > 0) all.Write(buffer, 0, n);
        }
        catch (IOException e) when (e.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
        {
        }
        return all.ToArray();
    }

    public static async Task<byte[]> ReadExactlyAsync(Stream stream, int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer, timeout.Token);
        return buffer;
    }
}

/// <summary>
/// The core, as the sandbox service reaches it: it reads one preamble line, records it, and answers with <see cref="Answer"/>'s line for it
/// (null: close with no answer; empty: never answer; text with no line end: written, and the connection left open). A connection it
/// answered <c>OK</c> is handed to the test on <see cref="Tunnels"/>.
/// </summary>
internal sealed class FakeCore : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentBag<TcpClient> _held = [];
    private int _accepted;

    public string Address => $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
    public ConcurrentQueue<string> Preambles { get; } = new();
    public Func<string, string?> Answer { get; set; } = _ => "OK\n";
    public Channel<NetworkStream> Tunnels { get; } = Channel.CreateUnbounded<NetworkStream>();
    /// <summary>Connections the sandbox service opened to it.</summary>
    public int Accepted => Volatile.Read(ref _accepted);

    public static Task<FakeCore> StartAsync()
    {
        var core = new FakeCore();
        core._listener.Start();
        _ = core.AcceptAsync();
        return Task.FromResult(core);
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _accepted);
                _held.Add(client);
                _ = ServeAsync(client);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            var stream = client.GetStream();
            var line = new List<byte>();
            var one = new byte[1];
            while (await stream.ReadAsync(one, _stop.Token) == 1)
            {
                line.Add(one[0]);
                if (one[0] == (byte)'\n') break;
            }
            var text = Encoding.ASCII.GetString([.. line]);
            Preambles.Enqueue(text);
            var answer = Answer(text);
            if (answer is null)
            {
                client.Dispose();
                return;
            }
            if (answer.Length == 0) return;
            await stream.WriteAsync(Encoding.ASCII.GetBytes(answer), _stop.Token);
            // "OK\n" and the server's first bytes may come in one write: the connection is a tunnel all the same.
            if (answer.StartsWith("OK\n", StringComparison.Ordinal)) await Tunnels.Writer.WriteAsync(stream, _stop.Token);
            // An answer that is not a line is left open: only the reader's own limit ends it.
            else if (answer.EndsWith('\n')) client.Dispose();
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or IOException or SocketException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        foreach (var client in _held) client.Dispose();
    }
}

/// <summary>Every line logged, formatted.</summary>
internal sealed class RecordingLog : ILogger<EgressSockets>
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Lines.Enqueue($"{logLevel}: {formatter(state, exception)}");
}
