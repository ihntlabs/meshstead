using System.Buffers;
using System.Net.Sockets;
using System.Text;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox;

/// <summary>
/// One network socket per workspace, which its machine reaches through its forwarder, in the folder and with the modes the backend's
/// placement gives it (<see cref="IEgressPlacement"/>; for containers <c>&lt;EgressDirectory&gt;/&lt;key&gt;/egress.sock</c>, mode 0666 in a folder of
/// its own, mode 0755), inside the egress folder, which is the sandbox user's own and mode 0700 (so no other account on the machine gets to any
/// socket). A workspace's machine is given only its own key's folder, so the socket a connection arrives on says which workspace made it:
/// <b>the key in every preamble to the core is the socket's</b>, never one a workspace sent.
/// <para>For each connection on a key's socket:</para>
/// <list type="number">
/// <item>one attempt is taken from the key's <see cref="AttemptCap"/> when it is accepted, before any byte is read; over it, a 403 with the
/// <c>TooFast</c> sentence, and nothing more is accepted on that socket until the next attempt is due; and at most <see cref="MaxOpenPerWorkspace"/> of the key's connections are open here at once (over it: the <c>TooMany</c> sentence);</item>
/// <item>one request head is read (<see cref="ProxyRequest"/>; a head it cannot read is a 400);</item>
/// <item>the core is asked (<see cref="CoreLink"/>), with the socket's key; its refusal is a 403 with that code's sentence, and a core that cannot
/// be reached, or that names a host that cannot, a 502;</item>
/// <item>on <c>OK</c> a tunnel gets <c>200 Connection established</c> (a plain-http request is passed on as it came) and bytes are copied both
/// ways unread, each side's end passed on as a half-close, until both ways end, either fails, or the key is closed.</item>
/// </list>
/// No answer holds the egress token or the preamble, and nothing is logged per connection.
/// </summary>
internal sealed class EgressSockets : IHostedService, IAsyncDisposable
{
    /// <summary>A key's connections open here at once, at most: the forwarder's own limit, and the core's default.</summary>
    public const int MaxOpenPerWorkspace = 64;
    private const int BufferBytes = 64 * 1024;
    private const UnixFileMode Mode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    internal static readonly byte[] Established = "HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray();
    /// <summary>How long a refusal sent before the request was read waits for the workspace's bytes before it closes.</summary>
    internal static readonly TimeSpan DrainTime = TimeSpan.FromSeconds(1);

    private readonly string _directory;
    private readonly string _onHost;
    private readonly IEgressPlacement _placement;
    private readonly CoreLink _core;
    private readonly TimeProvider _time;
    private readonly ILogger<EgressSockets> _log;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Listening> _listening = new(StringComparer.Ordinal);

    public EgressSockets(IOptions<SandboxSettings> options, IEgressPlacement placement, TimeProvider time, ILogger<EgressSockets> log)
    {
        var settings = options.Value;
        _directory = Path.GetFullPath(settings.EgressDirectory);
        _placement = placement;
        _onHost = placement.DirectoryOnHost;
        EgressSettings.TryCore(settings.EgressCore, out var host, out var port);
        _core = new CoreLink(host, port, settings.EgressToken, time);
        _time = time;
        _log = log;
    }

    public static string FolderWarning(string path, bool own, UnixFileMode mode) =>
        $"The workspace network folder {path} should belong to the sandbox user and be mode 0700; it is {(own ? "the sandbox user's" : "another user's")}, " +
        $"mode {Octal(mode)}. Fix: chown and chmod 0700 {path}";

    public static string FolderUnusable(string path) =>
        $"The workspace network folder {path} (Sandbox:EgressDirectory) can't be made or read by the sandbox user. Make it as that user, mode 0700 (see the README).";

    /// <summary>Where the backend's machines find their sockets.</summary>
    public IEgressPlacement Placement => _placement;

    /// <summary>Connections the key's socket has accepted (for the tests of the attempt cap); 0 for a key with no socket.</summary>
    internal int AcceptedOn(string key)
    {
        lock (_gate) return _listening.TryGetValue(key, out var listening) ? Volatile.Read(ref listening.Accepted) : 0;
    }

    /// <summary>The key's socket, as the service sees it.</summary>
    internal string SocketPath(string key) => Path.Join(Folder(key), _placement.SocketName);

    /// <summary>The keys whose socket this process has made and not closed since.</summary>
    public IReadOnlyList<string> ListeningKeys()
    {
        lock (_gate) return [.. _listening.Keys];
    }

    /// <summary>Whether this process has made the key's socket and not closed it since.</summary>
    public bool IsListening(string key)
    {
        lock (_gate) return _listening.ContainsKey(key);
    }

    /// <summary>
    /// The key's folder as the placement gives it, which must be inside the egress folder: the service deletes and makes that folder,
    /// so a placement must never name one elsewhere.
    /// </summary>
    private string Folder(string key)
    {
        var folder = Path.GetFullPath(_placement.FolderPath(Checked(key)));
        return folder.StartsWith(_directory.TrimEnd('/') + "/", StringComparison.Ordinal)
            ? folder
            : throw new InvalidOperationException("A workspace's network socket folder must be inside the egress folder.");
    }

    /// <summary>The microVMs' folder in the egress folder by default (<see cref="SandboxSettings.VmDirectory"/>): not a stray entry.</summary>
    internal const string VmFolderName = "vm";
    /// <summary>The container runner's workspace storage folder in the egress folder by default (<see cref="SandboxSettings.WorkspacesDirectory"/>): not a stray entry.</summary>
    internal const string WorkspacesFolderName = "workspaces";

    /// <summary>The key, when it is a workspace key: its folder's name, so no other name (<c>..</c>, a slash) can reach another path.</summary>
    private static string Checked(string key) =>
        WorkspaceKey.IsValid(key) ? key : throw new ArgumentException("Not a workspace key.", nameof(key));

    /// <summary>
    /// The key's socket, listening: made when it is not, with a stale file in its place removed; kept when it is (idempotent). Its folder and the
    /// socket are made with the placement's modes (for containers 0755, which the container's user needs to pass through, and 0666, since the
    /// container's user is not the sandbox user).
    /// </summary>
    public Task EnsureAsync(string key, CancellationToken ct)
    {
        var folder = Folder(key);
        var path = Path.Join(folder, _placement.SocketName);
        lock (_gate)
        {
            if (_listening.TryGetValue(key, out var current))
            {
                if (Exists(path)) return Task.CompletedTask;
                _listening.Remove(key);
                current.Stop();
            }
            if (IsLink(folder) || File.Exists(folder)) File.Delete(folder);
            Directory.CreateDirectory(folder);
            SetMode(folder, _placement.FolderMode);
            if (Exists(path)) File.Delete(path);
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                socket.Bind(new UnixDomainSocketEndPoint(path));
                // Before it listens: until then nothing can connect, whatever the umask made of it. Never through a link: the folder can
                // be written from the machine's side, which could swap the socket for one by now.
                SocketMode.Set(path, _placement.SocketMode);
                socket.Listen(128);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
            var listening = new Listening(key, socket, new AttemptCap(_time));
            _listening[key] = listening;
            _ = AcceptAsync(listening);
        }
        return Task.CompletedTask;
    }

    /// <summary>Stops accepting on the key's socket, deletes its folder, and cuts every connection of the key. Idempotent.</summary>
    public Task CloseAsync(string key)
    {
        var folder = Folder(key);
        Listening? listening;
        lock (_gate)
        {
            _listening.Remove(key, out listening);
            listening?.StopAccepting();
            if (IsLink(folder) || File.Exists(folder)) File.Delete(folder);
            else if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        listening?.Stop();
        return Task.CompletedTask;
    }

    /// <summary>What <c>/status</c> says about the egress folder: nothing when it is the sandbox user's and mode 0700.</summary>
    public IReadOnlyList<string> Warnings()
    {
        try
        {
            var mode = GetMode(_directory);
            var own = IsOwn(_directory, mode);
            return own && (mode & (UnixFileMode)0xFFF) == Mode0700 ? [] : [FolderWarning(_onHost, own, mode)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [FolderUnusable(_onHost)];
        }
    }

    /// <summary>
    /// Makes the egress folder (0700) when it is missing, and deletes every entry in it named like a workspace key: a socket of an earlier run
    /// has no listener behind it. Anything else is left alone, and counted in one warning.
    /// <para>
    /// A key's whole folder goes, not only its socket. A container of an earlier run that is still running binds that folder, and would lose
    /// its socket for good; it is never used so: the start removes every container of the prefix but the kept machines
    /// (<see cref="WorkspaceMachines.ReapOrphansAsync"/>), and stops those, which bind the folder again only when they are started, after
    /// <see cref="EnsureAsync"/> has made it anew. One whose removal or stop failed is replaced at its next use, since this process has made
    /// no socket for its key (<see cref="IsListening"/>).
    /// </para>
    /// </summary>
    public Task StartAsync(CancellationToken ct)
    {
        try
        {
            if (!Directory.Exists(_directory))
            {
                Directory.CreateDirectory(_directory);
                SetMode(_directory, Mode0700);
            }
            var others = 0;
            foreach (var entry in new DirectoryInfo(_directory).EnumerateFileSystemInfos())
            {
                if (!WorkspaceKey.IsValid(entry.Name))
                {
                    if (entry.Name != VmFolderName && entry.Name != WorkspacesFolderName) others++;
                    continue;
                }
                // A link to a folder is a DirectoryInfo, and deleting it deletes the link, never what it points at.
                if (entry is FileInfo) File.Delete(entry.FullName);
                else Directory.Delete(entry.FullName, recursive: true);
            }
            if (others > 0)
                _log.LogWarning("The workspace network folder {Folder} holds {Count} entries not named like a workspace; they were left alone", _onHost, others);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(FolderUnusable(_onHost), e);
        }
        return Task.CompletedTask;
    }

    /// <summary>Stops every socket and cuts every connection; the files stay, and the next start deletes them.</summary>
    public Task StopAsync(CancellationToken ct)
    {
        List<Listening> all;
        lock (_gate)
        {
            all = [.. _listening.Values];
            _listening.Clear();
        }
        foreach (var listening in all) listening.Stop();
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);

    /// <summary>The answer a workspace reads for a refusal: 403 for the core's verdicts, 502 when something could not be reached, 400 for a bad request.</summary>
    internal static byte[] Refusal(EgressAnswer answer)
    {
        var why = answer.Refused ?? throw new ArgumentException("Not a refusal.", nameof(answer));
        var status = why switch
        {
            EgressRefusal.Unreachable => "502 Bad Gateway",
            EgressRefusal.BadRequest => "400 Bad Request",
            _ => "403 Forbidden",
        };
        var body = Encoding.UTF8.GetBytes(EgressWire.Says(why, answer.Figure) + "\n");
        var head = $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        return [.. Encoding.ASCII.GetBytes(head), .. body];
    }

    /// <summary>
    /// Accepts on a key's socket, one attempt each. Over the rate, the connection that found the bucket empty is told so, and nothing more
    /// is accepted until the next attempt is due: a flood then waits in the kernel's backlog, at no cost to this service, and a workspace
    /// is answered <c>TooFast</c> at most once a pause.
    /// </summary>
    private async Task AcceptAsync(Listening listening)
    {
        try
        {
            while (true)
            {
                var socket = await listening.Socket.AcceptAsync(listening.Cut.Token);
                Interlocked.Increment(ref listening.Accepted);
                if (listening.Cap.TryTake())
                {
                    _ = ServeAsync(listening, socket);
                    continue;
                }
                _ = RefuseOverRateAsync(socket, listening.Cut.Token);
                await Task.Delay(listening.Cap.NextIn(), _time, listening.Cut.Token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Closed or stopped.
        }
    }

    /// <summary>One connection on a key's socket, from its head to its end. Never throws; owns <paramref name="socket"/>.</summary>
    private async Task ServeAsync(Listening listening, Socket socket)
    {
        var counted = false;
        try
        {
            await using var client = new NetworkStream(socket, ownsSocket: true);
            var cut = listening.Cut.Token;
            counted = true;
            if (Interlocked.Increment(ref listening.Open) > MaxOpenPerWorkspace)
            {
                await RefuseUnreadAsync(client, EgressAnswer.No(EgressRefusal.TooMany, MaxOpenPerWorkspace), cut);
                return;
            }
            if (await ProxyRequest.ReadAsync(client, _time, cut) is not { } request)
            {
                await client.WriteAsync(Refusal(EgressAnswer.No(EgressRefusal.BadRequest)), cut);
                return;
            }
            var (framed, answer, core) = await _core.AskAsync(new EgressPreamble(listening.Key, request.Kind, request.Host, request.Port), cut);
            if (!framed || answer is not { Refused: null } || core is null)
            {
                var refusal = !framed ? EgressAnswer.No(EgressRefusal.BadRequest)
                    : answer ?? EgressAnswer.No(EgressRefusal.Unreachable, CoreLink.AnswerSeconds);
                await client.WriteAsync(Refusal(refusal), cut);
                return;
            }
            await using (core)
            {
                if (request.Kind == EgressKind.Connect) await client.WriteAsync(Established, cut);
                else await core.WriteAsync(request.Head, cut);
                if (!request.After.IsEmpty) await core.WriteAsync(request.After, cut);
                await RelayAsync(client, core, cut);
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The workspace or the core went away, or the key was closed: nothing to answer.
        }
        catch (Exception e)
        {
            // The type only: a message could name the host.
            _log.LogWarning("An egress connection of {Workspace} failed: {Error}", listening.Key, e.GetType().Name);
        }
        finally
        {
            if (counted) Interlocked.Decrement(ref listening.Open);
        }
    }

    private async Task RefuseOverRateAsync(Socket socket, CancellationToken cut)
    {
        try
        {
            await using var client = new NetworkStream(socket, ownsSocket: true);
            await RefuseUnreadAsync(client, EgressAnswer.No(EgressRefusal.TooFast), cut);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The workspace went away, or the key was closed.
        }
    }

    /// <summary>
    /// A refusal sent before the request is read: written, the send side shut, and then up to <see cref="ProxyRequest.MaxHeadBytes"/> or
    /// <see cref="DrainTime"/> of what the workspace sends is read and thrown away, never looked at, before the close. Closing with bytes
    /// still unread would reset the workspace's end, and a relay in between (the forwarder) can then lose the answer.
    /// </summary>
    private async Task RefuseUnreadAsync(NetworkStream client, EgressAnswer answer, CancellationToken cut)
    {
        await client.WriteAsync(Refusal(answer), cut);
        client.Socket.Shutdown(SocketShutdown.Send);
        using var drain = new CancellationTokenSource(DrainTime, _time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(drain.Token, cut);
        var buffer = new byte[4096];
        var left = ProxyRequest.MaxHeadBytes;
        try
        {
            int n;
            while (left > 0 && (n = await client.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, left)), both.Token)) > 0) left -= n;
        }
        catch (OperationCanceledException) when (!cut.IsCancellationRequested)
        {
            // The workspace kept its end open: closed now.
        }
    }

    /// <summary>Copies both ways, unread, until both have ended (each end passed on as a half-close), either fails, or the key is cut.</summary>
    private static async Task RelayAsync(NetworkStream workspace, NetworkStream core, CancellationToken cut)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cut);
        var up = PumpAsync(workspace, core, stop.Token);
        var down = PumpAsync(core, workspace, stop.Token);
        var first = await Task.WhenAny(up, down);
        if (first.IsCompletedSuccessfully) await Task.WhenAny(first == up ? down : up);
        await stop.CancelAsync();
        try
        {
            await Task.WhenAll(up, down);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // A way that ended by a failure or the stop above.
        }
    }

    private static async Task PumpAsync(NetworkStream from, NetworkStream to, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            while (true)
            {
                var n = await from.ReadAsync(buffer.AsMemory(0, BufferBytes), ct);
                if (n == 0)
                {
                    try
                    {
                        to.Socket.Shutdown(SocketShutdown.Send);
                    }
                    catch (Exception e) when (e is SocketException or ObjectDisposedException)
                    {
                        // The other side is already gone; the other way ends on its own.
                    }
                    return;
                }
                await to.WriteAsync(buffer.AsMemory(0, n), ct);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>A file, a socket, a folder or a link (a dangling one too) at <paramref name="path"/>.</summary>
    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path) || IsLink(path);

    private static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

    /// <summary>
    /// True when the service's user owns <paramref name="path"/>: only the owner may change a mode, so setting the mode it already has is
    /// refused for anyone else and changes nothing for the owner. This holds only because the service has no capability (compose's
    /// <c>cap_drop: [ALL]</c>): with <c>CAP_FOWNER</c> every folder would read as its own.
    /// </summary>
    private static bool IsOwn(string path, UnixFileMode mode)
    {
        try
        {
            SetMode(path, mode);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The service runs only on Linux (rootless Podman, unix sockets).
    private static void SetMode(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        File.SetUnixFileMode(path, mode);
    }

    private static UnixFileMode GetMode(string path)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return File.GetUnixFileMode(path);
    }

    private static string Octal(UnixFileMode mode) => "0" + Convert.ToString((int)mode & 0xFFF, 8).PadLeft(3, '0');

    private sealed class Listening(string key, Socket socket, AttemptCap cap)
    {
        public int Open;
        public int Accepted;

        public string Key { get; } = key;
        public Socket Socket { get; } = socket;
        public AttemptCap Cap { get; } = cap;
        public CancellationTokenSource Cut { get; } = new();

        public void StopAccepting() => Socket.Dispose();

        public void Stop()
        {
            StopAccepting();
            try
            {
                Cut.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
