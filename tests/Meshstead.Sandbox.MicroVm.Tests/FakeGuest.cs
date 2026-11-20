using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using Meshstead.GuestProtocol;
using Meshstead.Sandbox.MicroVm;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// A launcher whose VMMs are stand-ins (<see cref="FakeVmm"/>): no process, no KVM. Each listens on the machine's real <c>sock/v</c>
/// and answers as cloud-hypervisor and the guest agent would (the <c>CONNECT</c> line, then the guest protocol's frames), so the
/// backend's own code, the guest client's and the host's run as they do on a real machine. Rows run anywhere.
/// </summary>
internal sealed class FakeLauncher : IVmmLauncher
{
    private readonly ConcurrentQueue<FakeVmm> _spawned = new();
    private int _n;

    /// <summary>Set on each new stand-in before it listens: the row's script for that boot.</summary>
    public Action<FakeVmm>? Configure { get; set; }

    /// <summary>Every stand-in spawned, in order.</summary>
    public IReadOnlyList<FakeVmm> Spawned => [.. _spawned];

    /// <summary>The stand-ins not yet reaped.</summary>
    public IReadOnlyList<FakeVmm> Running => [.. _spawned.Where(v => !v.Exited.IsCompleted)];

    public IVmm Spawn(VmmSpec spec)
    {
        var vmm = new FakeVmm(spec, 4_000_000 + Interlocked.Increment(ref _n));
        Configure?.Invoke(vmm);
        vmm.Listen();
        _spawned.Enqueue(vmm);
        return vmm;
    }
}

/// <summary>One stand-in VMM and its guest. Every exec it is asked for is kept (<see cref="Execs"/>), and the row's script answers it.</summary>
internal sealed class FakeVmm : IVmm
{
    private readonly TaskCompletionSource<VmmExit> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentBag<Socket> _connections = [];
    private Socket? _listener;
    private int _connects;
    private int _disposed;

    public FakeVmm(VmmSpec spec, int pid)
    {
        Spec = spec;
        Pid = pid;
        // Evidence of the order: the host's network socket, as it is when the machine's VMM is spawned.
        EgressSocketAtSpawn = File.Exists(spec.Folders.EgressSocket);
        // As the product's spawn does: the boot's secret on a disk in the machine's host folder (the stand-in never removes it).
        File.WriteAllBytes(spec.Folders.BootSecretImage, new byte[4096]);
    }

    public VmmSpec Spec { get; }
    public int Pid { get; }
    public BootSecret Secret { get; } = BootSecret.Create();
    public Task<VmmExit> Exited => _exited.Task;
    public bool EgressSocketAtSpawn { get; }

    /// <summary>What the guest says to the launcher's Hello.</summary>
    public HelloReply Reply { get; set; } = HelloReply.Bound;
    /// <summary>The guest's protocol in its Hello.</summary>
    public int Protocol { get; set; } = GuestWire.Version;
    /// <summary>A kill that is never reaped (a process stuck in the kernel).</summary>
    public bool NeverReaps { get; set; }
    /// <summary>When true, the VMM's end leaves the connections open (a transport that stalls): only the host's own bounds end them.</summary>
    public bool KeepConnectionsOnExit { get; set; }
    /// <summary>The <c>CONNECT</c> line of the n-th connection (0: the Hello's) is never answered when this says so.</summary>
    public Func<int, bool> StallConnect { get; set; } = _ => false;
    /// <summary>The VMM ends by itself when the n-th connection (0: the Hello's) arrives, when this says so.</summary>
    public Func<int, bool> DieOnConnect { get; set; } = _ => false;

    /// <summary>How an exec is answered; by default: the wrapper's line and exit 0, and guest-sleep powers the guest off.</summary>
    public Func<FakeExec, Task> Answer { get; set; } = DefaultAnswer;

    /// <summary>Every exec the guest was asked for, in order.</summary>
    public ConcurrentQueue<FakeExec> Execs { get; } = new();

    /// <summary>The launcher's Hello connection's CONNECT line arrived.</summary>
    public TaskCompletionSource HelloConnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A CONNECT line arrived for an exec (not the Hello's): set once.</summary>
    public TaskCompletionSource ExecConnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool Killed { get; private set; }

    /// <summary>How many connections the stand-in has accepted on its <c>sock/v</c>.</summary>
    public int Connections => Volatile.Read(ref _connects);

    public static async Task DefaultAnswer(FakeExec exec)
    {
        if (exec.IsGuestSleep)
        {
            exec.Vmm.PowerOff();
            exec.Done.TrySetResult();
            return;
        }
        await exec.StdoutAsync("4242 0\n");
        await exec.ExitAsync(0);
    }

    public void Listen()
    {
        _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _listener.Bind(new UnixDomainSocketEndPoint(Spec.Folders.VsockSocket));
        _listener.Listen(64);
        _ = AcceptAsync(_listener);
    }

    /// <summary>The guest powered off: the VMM exits by itself (0).</summary>
    public void PowerOff() => End(new VmmExit(0, VmmEnd.ByItself));

    /// <summary>The VMM dies of a signal nobody in the service sent (137).</summary>
    public void Crash() => End(new VmmExit(137, VmmEnd.ByItself));

    public void Kill()
    {
        Killed = true;
        if (!NeverReaps) End(new VmmExit(137, VmmEnd.Killed));
    }

    /// <summary>A stuck VMM's reap comes at last.</summary>
    public void ReapNow() => End(new VmmExit(137, VmmEnd.Killed));

    private void End(VmmExit exit)
    {
        if (_exited.Task.IsCompleted) return;
        try { _listener?.Dispose(); } catch (ObjectDisposedException) { }
        if (!KeepConnectionsOnExit)
            foreach (var c in _connections)
                try { c.Dispose(); } catch (ObjectDisposedException) { }
        _exited.TrySetResult(exit);
    }

    /// <summary>The backend let go of the VMM's process handle (it does once the VMM is reaped, however late).</summary>
    public bool Disposed => Volatile.Read(ref _disposed) != 0;

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }

    private async Task AcceptAsync(Socket listener)
    {
        while (true)
        {
            Socket client;
            try { client = await listener.AcceptAsync(); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { return; }
            _connections.Add(client);
            var n = Interlocked.Increment(ref _connects) - 1;
            _ = Task.Run(() => ServeAsync(client, n));
        }
    }

    private async Task ServeAsync(Socket client, int n)
    {
        try
        {
            await using var stream = new NetworkStream(client, ownsSocket: true);
            var line = new List<byte>();
            var one = new byte[1];
            while (await stream.ReadAsync(one) == 1 && one[0] != (byte)'\n') line.Add(one[0]);
            if (Encoding.ASCII.GetString([.. line]) != "CONNECT 600") return;
            if (n > 0) ExecConnected.TrySetResult();
            else HelloConnected.TrySetResult();
            if (DieOnConnect(n))
            {
                Crash();
                return;
            }
            if (StallConnect(n))
            {
                await Exited;
                return;
            }
            await stream.WriteAsync("OK 600\n"u8.ToArray());
            var first = await FrameCodec.ReadAsync(stream, Sender.Host, CancellationToken.None);
            if (first is not { } frame || !Secret.Matches(frame.Payload)) return;
            if (frame.Type == FrameType.Hello)
            {
                switch (Reply)
                {
                    case HelloReply.Bound:
                        await FrameCodec.WriteAsync(stream, Sender.Guest, FrameType.Hello, new GuestHello(Protocol, WorkspaceState.Ok).Encode(), CancellationToken.None);
                        break;
                    case HelloReply.Unmountable:
                        await FrameCodec.WriteAsync(stream, Sender.Guest, FrameType.Hello, new GuestHello(Protocol, WorkspaceState.Unmountable).Encode(), CancellationToken.None);
                        break;
                    case HelloReply.AlreadyBound:
                        await FrameCodec.WriteAsync(stream, Sender.Guest, FrameType.Error, FrameCodec.Int((int)GuestError.AlreadyBound), CancellationToken.None);
                        break;
                    case HelloReply.Silent:
                        await Exited;
                        break;
                }
                return;
            }
            if (frame.Type != FrameType.Auth) return;
            if (await FrameCodec.ReadAsync(stream, Sender.Host, CancellationToken.None) is not { Type: FrameType.Exec } exec) return;
            var request = ExecRequest.Decode(exec.Payload) ?? throw new InvalidOperationException("A bad exec request.");
            var fake = new FakeExec(this, request, stream);
            Execs.Enqueue(fake);
            _ = fake.FeedAsync();
            await Answer(fake);
            // The connection lasts until the row's answer ends it, or (but for a transport that stalls) the VMM's end.
            await (KeepConnectionsOnExit ? fake.Done.Task : Task.WhenAny(fake.Done.Task, Exited));
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or EndOfStreamException or OperationCanceledException)
        {
        }
    }
}

public enum HelloReply { Bound, Unmountable, AlreadyBound, Silent }

/// <summary>One exec in a stand-in guest: its request, what the host fed its stdin, and the row's way to answer.</summary>
internal sealed class FakeExec(FakeVmm vmm, ExecRequest request, Stream stream)
{
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly StringBuilder _stdin = new();

    public FakeVmm Vmm { get; } = vmm;
    public ExecRequest Request { get; } = request;
    /// <summary>The host closed the command's stdin (a StdinEnd frame).</summary>
    public TaskCompletionSource StdinEnded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Set once the row has answered (an Exit), so the connection may end.</summary>
    public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int StdinFrames { get; private set; }
    /// <summary>The host sent the stdin's end as a frame (not only closed the connection).</summary>
    public bool SawStdinEnd { get; private set; }

    public string Stdin
    {
        get { lock (_stdin) return _stdin.ToString(); }
    }

    public bool IsGuestSleep => Request.Argv.Contains(LowerHeads.GuestSleep);
    public bool IsGuestBusy => Request.Argv.Contains(LowerHeads.GuestBusy);
    /// <summary>The host's command (the wrapper), as opposed to one of its own execs.</summary>
    public bool IsCommand => Request.Argv is ["/bin/sh", "-c", ..] && Request.User == ExecRequest.AgentUser;

    public override string ToString() => $"{Request.User} {string.Join(' ', Request.Argv)}";

    public Task StdoutAsync(string text) => SendAsync(FrameType.Stdout, Encoding.UTF8.GetBytes(text));

    public async Task ExitAsync(int code)
    {
        await SendAsync(FrameType.Exit, FrameCodec.Int(code));
        Done.TrySetResult();
    }

    private async Task SendAsync(FrameType type, byte[] payload)
    {
        await _write.WaitAsync();
        try { await FrameCodec.WriteAsync(stream, Sender.Guest, type, payload, CancellationToken.None); }
        finally { _write.Release(); }
    }

    public async Task FeedAsync()
    {
        try
        {
            while (await FrameCodec.ReadAsync(stream, Sender.Host, CancellationToken.None) is { } frame)
            {
                if (frame.Type == FrameType.Stdin)
                {
                    StdinFrames++;
                    lock (_stdin) _stdin.Append(Encoding.UTF8.GetString(frame.Payload));
                }
                else if (frame.Type == FrameType.StdinEnd)
                {
                    SawStdinEnd = true;
                    break;
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or EndOfStreamException) { }
        StdinEnded.TrySetResult();
    }
}
