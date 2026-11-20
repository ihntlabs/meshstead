using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Meshstead.GuestProtocol;
using Meshstead.GuestAgent;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// The agent's gates, with no KVM (plan T2; these run everywhere): which vsock peer it talks to (row 3's CI backing), and what one
/// connection must open with (rows 13 and 14's CI backing), driven over a unix socket pair with the agent's own
/// <see cref="Connection"/> and a stand-in for its command start (a plain process, no guest heads).
/// </summary>
public sealed class AcceptFilterTests
{
    [Theory]
    [InlineData(0u, false)]
    [InlineData(1u, false)]  // VMADDR_CID_LOCAL: a guest process over loopback
    [InlineData(2u, true)]   // the host
    [InlineData(3u, false)]  // the guest's own CID
    [InlineData(4u, false)]
    [InlineData(0xFFFFFFFFu, false)]
    public void only_the_host_is_accepted(uint cid, bool allowed) => AcceptFilter.Allows(cid).ShouldBe(allowed);

    private static readonly GuestHello Hello = new(GuestWire.Version, WorkspaceState.Ok);

    /// <summary>The stand-in start: runs the argv as given, its environment the request's.</summary>
    private static Process Start(ExecRequest request)
    {
        var start = new ProcessStartInfo(request.Argv[0]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in request.Argv.Skip(1)) start.ArgumentList.Add(a);
        start.Environment.Clear();
        return Process.Start(start)!;
    }

    /// <summary>One connection to a fresh <see cref="Connection"/> over <paramref name="binding"/>: the host's end, and the agent's run.</summary>
    private static (NetworkStream Host, Task Agent) Connect(BootBinding binding, Func<ExecRequest, Process>? start = null)
    {
        var pair = SocketPair();
        var agent = new Connection(new NetworkStream(pair.Agent, ownsSocket: true), binding, start ?? Start, Hello).RunAsync();
        return (new NetworkStream(pair.Host, ownsSocket: true), agent);
    }

    private static (Socket Host, Socket Agent) SocketPair()
    {
        var path = Path.Combine(Path.GetTempPath(), "mstest-pair-" + Guid.NewGuid().ToString("N")[..8]);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(1);
        var host = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        host.Connect(new UnixDomainSocketEndPoint(path));
        var agent = listener.Accept();
        File.Delete(path);
        return (host, agent);
    }

    private static async Task<List<Frame>> ReadAllAsync(Stream stream)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var frames = new List<Frame>();
        try { while (await FrameCodec.ReadAsync(stream, Sender.Guest, limit.Token) is { } f) frames.Add(f); }
        catch (IOException) { } // a reset: the agent closed without reading what was sent
        return frames;
    }

    private static async Task<List<Frame>> HelloAsync(BootBinding binding, BootSecret secret)
    {
        var (host, agent) = Connect(binding);
        await using (host)
        {
            await FrameCodec.WriteAsync(host, Sender.Host, FrameType.Hello, secret.Bytes, default);
            var frames = await ReadAllAsync(host);
            await agent;
            return frames;
        }
    }

    private static async Task<(List<Frame> Frames, string Marker)> ExecAsync(BootBinding binding, Action<Stream> opening)
    {
        var marker = Path.Combine(Path.GetTempPath(), "mstest-marker-" + Guid.NewGuid().ToString("N")[..8]);
        var (host, agent) = Connect(binding);
        await using (host)
        {
            try
            {
                opening(host);
                await FrameCodec.WriteAsync(host, Sender.Host, FrameType.Exec,
                    new ExecRequest(["/bin/sh", "-c", $"echo ran > {marker}; echo out"], "root", [], "/").Encode(), default);
            }
            catch (Exception e) when (e is IOException or AggregateException) { } // the agent closed first
            var frames = await ReadAllAsync(host);
            await agent;
            return (frames, marker);
        }
    }

    [Fact]
    public async Task the_boot_secrets_hello_binds_and_the_secret_then_drives_the_agent()
    {
        var secret = BootSecret.Create();
        var binding = new BootBinding(secret);
        var hello = await HelloAsync(binding, secret);
        hello.Select(f => f.Type).ShouldBe([FrameType.Hello]);
        GuestHello.Decode(hello[0].Payload).ShouldBe(Hello);

        var (frames, marker) = await ExecAsync(binding, s => FrameCodec.WriteAsync(s, Sender.Host, FrameType.Auth, secret.Bytes, default).AsTask().Wait());
        try
        {
            File.Exists(marker).ShouldBeTrue();
            frames.Last().Type.ShouldBe(FrameType.Exit);
            frames.Last().Int.ShouldBe(0);
            Encoding.UTF8.GetString([.. frames.Where(f => f.Type == FrameType.Stdout).SelectMany(f => f.Payload)]).ShouldBe("out\n");
        }
        finally
        {
            File.Delete(marker);
        }
    }

    /// <summary>
    /// A peer that comes first with another secret (an escapee racing the boot) never binds: it is closed with nothing said, and the
    /// host's Hello with the boot's secret still binds.
    /// </summary>
    [Fact]
    public async Task a_hello_with_another_secret_never_binds()
    {
        var secret = BootSecret.Create();
        var binding = new BootBinding(secret);
        (await HelloAsync(binding, BootSecret.Create())).ShouldBeEmpty("a Hello with another secret was answered");
        var (frames, marker) = await ExecAsync(binding, s => FrameCodec.WriteAsync(s, Sender.Host, FrameType.Auth, secret.Bytes, default).AsTask().Wait());
        var ran = File.Exists(marker);
        File.Delete(marker);
        frames.ShouldBeEmpty("an Auth before the host's own Hello was answered");
        ran.ShouldBeFalse("an Exec before the host's own Hello ran");
        (await HelloAsync(binding, secret)).Single().Type.ShouldBe(FrameType.Hello, "the host's Hello no longer binds");
    }

    [Fact]
    public async Task without_the_secret_nothing_runs_and_nothing_is_said()
    {
        var secret = BootSecret.Create();
        var binding = new BootBinding(secret);
        (await HelloAsync(binding, secret)).Single().Type.ShouldBe(FrameType.Hello);

        // An Exec with no Auth, then a wrong secret: closed unread, the command's marker absent.
        var noAuth = await ExecAsync(binding, _ => { });
        var wrong = await ExecAsync(binding, s => FrameCodec.WriteAsync(s, Sender.Host, FrameType.Auth, BootSecret.Create().Bytes, default).AsTask().Wait());
        var ran = (NoAuth: File.Exists(noAuth.Marker), Wrong: File.Exists(wrong.Marker));
        File.Delete(noAuth.Marker);
        File.Delete(wrong.Marker);
        noAuth.Frames.ShouldBeEmpty();
        ran.NoAuth.ShouldBeFalse("an Exec without Auth ran");
        wrong.Frames.ShouldBeEmpty();
        ran.Wrong.ShouldBeFalse("an Exec with a wrong secret ran");
    }

    /// <summary>A second Hello with the boot's secret is answered AlreadyBound (to the host, a compromise); one with another secret, nothing.</summary>
    [Fact]
    public async Task a_second_hello_is_refused()
    {
        var secret = BootSecret.Create();
        var binding = new BootBinding(secret);
        (await HelloAsync(binding, secret)).Single().Type.ShouldBe(FrameType.Hello);
        var again = await HelloAsync(binding, secret);
        again.Single().Type.ShouldBe(FrameType.Error);
        again.Single().Int.ShouldBe((int)GuestError.AlreadyBound);
        (await HelloAsync(binding, BootSecret.Create())).ShouldBeEmpty();
        binding.Verify(secret.Bytes.Span).ShouldBeTrue();
    }

    [Fact]
    public async Task an_unbound_agent_takes_no_auth()
    {
        var secret = BootSecret.Create();
        var binding = new BootBinding(secret);
        var (frames, marker) = await ExecAsync(binding, s => FrameCodec.WriteAsync(s, Sender.Host, FrameType.Auth, secret.Bytes, default).AsTask().Wait());
        var ran = File.Exists(marker);
        File.Delete(marker);
        frames.ShouldBeEmpty();
        ran.ShouldBeFalse();
    }

    // ------------------------------------------------------------------------------------------------- admission (row 3's CI)

    private sealed class Probe : MemoryStream
    {
        public bool Disposed { get; private set; }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }

    /// <summary>
    /// What the agent's accept loop does with each connection (<see cref="Admission"/>, the loop's only call): a peer other than
    /// the host is closed and never served; the host is served; past the most at once, closed; a served one counts until it ends.
    /// </summary>
    [Fact]
    public async Task admission_serves_only_the_host_and_at_most_max()
    {
        var served = new List<Stream>();
        var release = new TaskCompletionSource();
        var admission = new Admission(async s => { lock (served) served.Add(s); await release.Task; }, max: 2);
        foreach (var cid in new uint[] { 0, 1, 3, 4, 0xFFFFFFFF })
        {
            var guest = new Probe();
            admission.Handle(guest, cid).ShouldBeNull($"a connection from CID {cid} was served");
            guest.Disposed.ShouldBeTrue();
        }
        var a = admission.Handle(new Probe(), 2);
        var b = admission.Handle(new Probe(), 2);
        var third = new Probe();
        admission.Handle(third, 2).ShouldBeNull("a third at once was served");
        third.Disposed.ShouldBeTrue();
        (a is not null && b is not null).ShouldBeTrue("the host's connections were not served");
        release.SetResult();
        await Task.WhenAll(a!, b!);
        admission.Open.ShouldBe(0);
        lock (served) served.Count.ShouldBe(2);
    }

    // ------------------------------------------------------------------------------------------------- accept errors (S7)

    /// <summary>An accept that fails for want of a resource is tried again after a short wait; any other error ends the loop.</summary>
    [Fact]
    public void accept_backs_off_on_resource_errors_and_carries_on()
    {
        var errors = new Queue<int>([24, 23, 105, 12, 4, 103]); // EMFILE, ENFILE, ENOBUFS, ENOMEM, EINTR, ECONNABORTED
        var waits = new List<TimeSpan>();
        var (fd, cid) = VsockListener.AcceptLoop(() => errors.Count > 0 ? (-1, 0u, errors.Dequeue()) : (42, 2u, 0), waits.Add);
        (fd, cid).ShouldBe((42, 2u));
        waits.ShouldBe(Enumerable.Repeat(VsockListener.ResourceBackoff, 4));
        Should.Throw<IOException>(() => VsockListener.AcceptLoop(() => (-1, 0u, 9 /* EBADF */), waits.Add));
    }
}
