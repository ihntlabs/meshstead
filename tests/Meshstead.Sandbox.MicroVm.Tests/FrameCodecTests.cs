using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using Meshstead.GuestProtocol;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.MicroVm;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>The guest protocol's codec, with no KVM (plan T2; these run everywhere).</summary>
public sealed class FrameCodecTests
{
    [Fact]
    public async Task frames_round_trip_with_their_type_and_payload()
    {
        using var stream = new MemoryStream();
        var secret = BootSecret.Create();
        await FrameCodec.WriteAsync(stream, Sender.Host, FrameType.Hello, secret.Bytes, default);
        await FrameCodec.WriteAsync(stream, Sender.Host, FrameType.StdinEnd, ReadOnlyMemory<byte>.Empty, default);
        await FrameCodec.WriteAsync(stream, Sender.Host, FrameType.TcpConnect, FrameCodec.Port(5173), default);
        stream.Position = 0;
        var hello = await FrameCodec.ReadAsync(stream, Sender.Host, default);
        hello!.Value.Type.ShouldBe(FrameType.Hello);
        secret.Matches(hello.Value.Payload).ShouldBeTrue();
        (await FrameCodec.ReadAsync(stream, Sender.Host, default))!.Value.Type.ShouldBe(FrameType.StdinEnd);
        var tcpReq = (await FrameCodec.ReadAsync(stream, Sender.Host, default))!.Value;
        tcpReq.Type.ShouldBe(FrameType.TcpConnect);
        FrameCodec.ReadPort(tcpReq.Payload).ShouldBe((ushort)5173);
        (await FrameCodec.ReadAsync(stream, Sender.Host, default)).ShouldBeNull("a clean end of the stream");

        stream.SetLength(0);
        await FrameCodec.WriteAsync(stream, Sender.Guest, FrameType.Exit, FrameCodec.Int(-3), default);
        await FrameCodec.WriteAsync(stream, Sender.Guest, FrameType.Hello, new GuestHello(2, WorkspaceState.Unmountable).Encode(), default);
        await FrameCodec.WriteAsync(stream, Sender.Guest, FrameType.TcpConnected, ReadOnlyMemory<byte>.Empty, default);
        stream.Position = 0;
        (await FrameCodec.ReadAsync(stream, Sender.Guest, default))!.Value.Int.ShouldBe(-3);
        GuestHello.Decode((await FrameCodec.ReadAsync(stream, Sender.Guest, default))!.Value.Payload).ShouldBe(new GuestHello(2, WorkspaceState.Unmountable));
        (await FrameCodec.ReadAsync(stream, Sender.Guest, default))!.Value.Type.ShouldBe(FrameType.TcpConnected);
        stream.ToArray()[..5].ShouldBe(new byte[] { 8, 0, 0, 0, 4 }, "type, then the length big-endian");
    }

    /// <summary>The limits per direction (§3): checked on the header, before a payload byte is read.</summary>
    [Theory]
    [InlineData(Sender.Guest, FrameType.Stdout, GuestLimits.OutputBytes + 1)]
    [InlineData(Sender.Guest, FrameType.Stderr, 65 * 1024)]
    [InlineData(Sender.Guest, FrameType.Exit, 5)]
    [InlineData(Sender.Guest, FrameType.Error, 8)]
    [InlineData(Sender.Guest, FrameType.Hello, 6)]
    [InlineData(Sender.Guest, FrameType.Exec, 10)]  // a type only the host sends
    [InlineData(Sender.Host, FrameType.Stdout, 10)] // a type only the guest sends
    [InlineData(Sender.Host, FrameType.Exec, GuestLimits.ExecBytes + 1)]
    [InlineData(Sender.Host, FrameType.Stdin, GuestLimits.StdinBytes + 1)]
    [InlineData(Sender.Host, FrameType.Auth, 31)]
    [InlineData(Sender.Host, FrameType.Hello, 33)]
    [InlineData(Sender.Host, FrameType.StdinEnd, 1)]
    [InlineData(Sender.Host, FrameType.TcpConnect, 3)]
    [InlineData(Sender.Guest, FrameType.TcpConnected, 1)]
    [InlineData(Sender.Guest, FrameType.TcpConnect, 2)]
    [InlineData(Sender.Host, FrameType.TcpConnected, 0)]
    [InlineData(Sender.Host, (FrameType)0, 0)]
    [InlineData(Sender.Guest, (FrameType)200, 1)]
    public async Task a_frame_outside_its_limits_is_refused_before_its_payload(Sender from, FrameType type, int length)
    {
        var header = new byte[5];
        header[0] = (byte)type;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(1), (uint)length);
        using var stream = new MemoryStream(header); // no payload at all: a check after reading it would end the stream instead
        await Should.ThrowAsync<GuestProtocolException>(async () => await FrameCodec.ReadAsync(stream, from, default));
        await Should.ThrowAsync<GuestProtocolException>(async () => await FrameCodec.WriteAsync(new MemoryStream(), from, type, new byte[length], default));
    }

    [Fact]
    public async Task the_largest_allowed_frames_pass()
    {
        foreach (var (from, type, length) in new[]
                 {
                     (Sender.Host, FrameType.Exec, GuestLimits.ExecBytes), (Sender.Host, FrameType.Stdin, GuestLimits.StdinBytes),
                     (Sender.Guest, FrameType.Stdout, GuestLimits.OutputBytes), (Sender.Guest, FrameType.Stderr, GuestLimits.OutputBytes),
                 })
        {
            using var stream = new MemoryStream();
            await FrameCodec.WriteAsync(stream, from, type, new byte[length], default);
            stream.Position = 0;
            (await FrameCodec.ReadAsync(stream, from, default))!.Value.Payload.Length.ShouldBe(length);
        }
    }

    [Fact]
    public async Task a_stream_that_ends_inside_a_frame_is_an_error()
    {
        await Should.ThrowAsync<EndOfStreamException>(async () => await FrameCodec.ReadAsync(new MemoryStream([6, 0, 0]), Sender.Guest, default));
        await Should.ThrowAsync<EndOfStreamException>(async () => await FrameCodec.ReadAsync(new MemoryStream([6, 0, 0, 0, 9, 1, 2]), Sender.Guest, default));
    }

    [Fact]
    public void an_exec_request_round_trips_and_a_bad_one_is_refused()
    {
        var request = new ExecRequest(["/bin/sh", "-c", "echo hi"], "agent", ["PATH=/usr/bin", "A=b=c"], "/workspace");
        var decoded = ExecRequest.Decode(request.Encode())!;
        decoded.Argv.ShouldBe(request.Argv);
        decoded.Env.ShouldBe(request.Env);
        (decoded.User, decoded.Cwd).ShouldBe(("agent", "/workspace"));
        Encoding.UTF8.GetString(request.Encode()).ShouldContain("\"argv\":");

        ExecRequest.Decode("{"u8).ShouldBeNull();
        ExecRequest.Decode("{\"argv\":[],\"user\":\"agent\",\"env\":[],\"cwd\":\"/\"}"u8).ShouldBeNull();
        ExecRequest.Decode("{\"argv\":[\"/x\"],\"user\":\"nobody\",\"env\":[],\"cwd\":\"/\"}"u8).ShouldBeNull();
        ExecRequest.Decode("{\"argv\":[\"/x\"],\"user\":\"root\",\"env\":[\"NOEQUALS\"],\"cwd\":\"/\"}"u8).ShouldBeNull();
        ExecRequest.Decode("{\"argv\":[\"/x\"],\"user\":\"root\",\"env\":[\"=x\"],\"cwd\":\"/\"}"u8).ShouldBeNull();
        ExecRequest.Decode("{\"argv\":[\"/x\"],\"user\":\"root\",\"env\":[],\"cwd\":\"relative\"}"u8).ShouldBeNull();
        ExecRequest.Decode("{\"argv\":[\"a\\u0000b\"],\"user\":\"root\",\"env\":[],\"cwd\":\"/\"}"u8).ShouldBeNull();
        ExecRequest.Decode("{\"argv\":[\"/x\"],\"user\":\"root\",\"env\":[],\"cwd\":\"/\"}"u8).ShouldNotBeNull();
    }

    /// <summary>The program is an absolute path: nothing in a guest is looked up through PATH (the host's check and the agent's).</summary>
    [Fact]
    public async Task a_program_by_name_is_refused()
    {
        new ExecRequest(["sh", "-c", "true"], "agent", [], "/").IsValid().ShouldBeFalse();
        new ExecRequest(["./run"], "agent", [], "/").IsValid().ShouldBeFalse();
        new ExecRequest(["/bin/sh", "-c", "true"], "agent", [], "/").IsValid().ShouldBeTrue();
        await Should.ThrowAsync<ArgumentException>(() => GuestClient.PrepareExecAsync("/nonexistent/v", BootSecret.Create(), ExecUser.Agent, ["sh"], [], default));
    }

    /// <summary>The variables that steer the loader or a shell before the command runs are refused, whatever their value.</summary>
    [Theory]
    [InlineData("LD_PRELOAD=/tmp/x.so")]
    [InlineData("LD_LIBRARY_PATH=/tmp")]
    [InlineData("LD_AUDIT=/tmp/a.so")]
    [InlineData("GCONV_PATH=/tmp")]
    [InlineData("LOCPATH=/tmp")]
    [InlineData("BASH_ENV=/tmp/rc")]
    [InlineData("ENV=/tmp/rc")]
    public void a_loader_or_shell_variable_is_refused(string entry)
    {
        new ExecRequest(["/bin/true"], "agent", ["PATH=/usr/bin", entry], "/").IsValid().ShouldBeFalse(entry);
        ExecRequest.Decode(new ExecRequest(["/bin/true"], "agent", ["PATH=/usr/bin", entry], "/").Encode()).ShouldBeNull(entry);
        new ExecRequest(["/bin/true"], "agent", ["PATH=/usr/bin", "LDX=1", "MY_ENV=1", "HOME=/workspace"], "/").IsValid().ShouldBeTrue();
    }

    [Fact]
    public void a_boot_secret_matches_only_itself_and_never_prints()
    {
        var a = BootSecret.Create();
        var b = BootSecret.Create();
        a.Matches(a.Bytes.Span).ShouldBeTrue();
        a.Matches(b.Bytes.Span).ShouldBeFalse();
        a.Matches(a.Bytes.Span[..31]).ShouldBeFalse();
        BootSecret.From(a.Bytes.Span).Matches(a.Bytes.Span).ShouldBeTrue();
        a.ToString().ShouldNotContain(Convert.ToHexString(a.Bytes.Span[..4]), Case.Insensitive);
        Should.Throw<ArgumentException>(() => BootSecret.From(new byte[16]));
    }
}

/// <summary>
/// Plan T2, row 5 (CI): the host drops a hostile peer. A stand-in for cloud-hypervisor's socket (a unix listener that answers
/// <c>CONNECT</c> and then plays the guest) sends a frame over the guest's limit, an unknown type, a 33-byte <c>OK</c> line, and
/// nothing at all; each ends the command within its deadline, with the connection closed and the host's memory bounded.
/// </summary>
public sealed class HostilePeerTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "mstest-peer-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly BootSecret _secret = BootSecret.Create();

    public HostilePeerTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static byte[] Header(byte type, uint length)
    {
        var header = new byte[5];
        header[0] = type;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(1), length);
        return header;
    }

    /// <summary>The host's exec against a peer that sends <paramref name="reply"/> after the Exec frame; what the host ends with.</summary>
    private async Task<(int? Exit, string Stdout, bool PeerSawClose, TimeSpan Took)> RunAgainstAsync(Func<Stream, Task> reply, string okLine = "OK 1073741824\n",
        TimeSpan? deadline = null)
    {
        await using var peer = new FakeVmmSocket(Path.Combine(_folder, "v"), okLine, async stream =>
        {
            (await FrameCodec.ReadAsync(stream, Sender.Host, default))!.Value.Type.ShouldBe(FrameType.Auth);
            (await FrameCodec.ReadAsync(stream, Sender.Host, default))!.Value.Type.ShouldBe(FrameType.Exec);
            await reply(stream);
        });
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pending = await GuestClient.PrepareExecAsync(peer.Path, _secret, ExecUser.Agent, ["/bin/true"], [], budget.Token);
        using var limit = new CancellationTokenSource(deadline ?? TimeSpan.FromSeconds(10));
        await using var session = await pending.StartAsync(limit.Token);
        var stdout = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var read = await session.ReadAsync(buffer, CancellationToken.None); // the session's own deadline ends it
            if (read.Stream == ExecStream.End) break;
            stdout.Write(buffer, 0, read.Count);
        }
        var exit = await session.ExitCodeAsync(CancellationToken.None);
        var closed = await peer.SawCloseAsync(TimeSpan.FromSeconds(5));
        return (exit, Encoding.UTF8.GetString(stdout.ToArray()), closed, clock.Elapsed);
    }

    [Fact]
    public async Task a_well_behaved_peer_is_heard()
    {
        var run = await RunAgainstAsync(async s =>
        {
            await FrameCodec.WriteAsync(s, Sender.Guest, FrameType.Stdout, "hi\n"u8.ToArray(), default);
            await FrameCodec.WriteAsync(s, Sender.Guest, FrameType.Exit, FrameCodec.Int(7), default);
        });
        (run.Exit, run.Stdout).ShouldBe((7, "hi\n"));
    }

    [Fact]
    public async Task a_frame_over_the_guests_limit_is_lost_and_closed()
    {
        var run = await RunAgainstAsync(async s =>
        {
            await s.WriteAsync(Header((byte)FrameType.Stdout, 65 * 1024));
            await s.WriteAsync(new byte[65 * 1024]);
            await FrameCodec.WriteAsync(s, Sender.Guest, FrameType.Exit, FrameCodec.Int(0), default);
        });
        run.Exit.ShouldBeNull("a 65 KiB frame must end the command as lost");
        run.Stdout.ShouldBeEmpty();
        run.PeerSawClose.ShouldBeTrue();
    }

    [Fact]
    public async Task a_huge_length_is_refused_without_allocating_it()
    {
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var run = await RunAgainstAsync(async s =>
        {
            await s.WriteAsync(Header((byte)FrameType.Stdout, 0x7FFFFFF0));
            await s.WriteAsync(new byte[1024]);
        });
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        run.Exit.ShouldBeNull();
        run.PeerSawClose.ShouldBeTrue();
        allocated.ShouldBeLessThan(256L << 20, "the host allocated what a hostile length asked for");
    }

    [Fact]
    public async Task an_unknown_type_is_lost_and_closed()
    {
        var run = await RunAgainstAsync(async s =>
        {
            await s.WriteAsync(Header(77, 1));
            await s.WriteAsync(new byte[1]);
            await FrameCodec.WriteAsync(s, Sender.Guest, FrameType.Exit, FrameCodec.Int(0), default);
        });
        run.Exit.ShouldBeNull();
        run.PeerSawClose.ShouldBeTrue();
    }

    [Fact]
    public async Task a_peer_that_never_answers_is_lost_at_the_deadline()
    {
        var run = await RunAgainstAsync(_ => Task.CompletedTask, deadline: TimeSpan.FromSeconds(1));
        run.Exit.ShouldBeNull();
        run.Took.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        run.PeerSawClose.ShouldBeTrue();
    }

    /// <summary>A 33-byte reply to CONNECT is refused before any frame: the exec is never prepared, so it never ran.</summary>
    [Fact]
    public async Task a_long_ok_line_refuses_the_connection()
    {
        var line = "OK " + new string('1', 29) + "\n"; // 33 bytes
        line.Length.ShouldBe(33);
        await using var peer = new FakeVmmSocket(Path.Combine(_folder, "v"), line, _ => Task.CompletedTask);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Should.ThrowAsync<GuestProtocolException>(() => GuestClient.PrepareExecAsync(peer.Path, _secret, ExecUser.Agent, ["/bin/true"], [], budget.Token));
        (await peer.SawCloseAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();
        // 32 bytes is still CH's answer.
        await using var fine = new FakeVmmSocket(Path.Combine(_folder, "w"), "OK " + new string('1', 28) + "\n", _ => Task.CompletedTask);
        await using var pending = await GuestClient.PrepareExecAsync(fine.Path, _secret, ExecUser.Agent, ["/bin/true"], [], budget.Token);
    }

    [Fact]
    public async Task a_peer_that_never_answers_the_handshake_is_bounded_by_the_budget()
    {
        await using var peer = new FakeVmmSocket(Path.Combine(_folder, "v"), okLine: null, _ => Task.CompletedTask);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await Should.ThrowAsync<OperationCanceledException>(() => GuestClient.PrepareExecAsync(peer.Path, _secret, ExecUser.Agent, ["/bin/true"], [], budget.Token));
    }
}

/// <summary>A stand-in for cloud-hypervisor's hybrid vsock socket: answers one <c>CONNECT</c> with <c>okLine</c> (or never), then plays the guest.</summary>
internal sealed class FakeVmmSocket : IAsyncDisposable
{
    private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _serve;

    public FakeVmmSocket(string path, string? okLine, Func<Stream, Task> guest)
    {
        Path = path;
        _listener.Bind(new UnixDomainSocketEndPoint(path));
        _listener.Listen(4);
        _serve = Task.Run(async () =>
        {
            using var client = await _listener.AcceptAsync();
            await using var stream = new NetworkStream(client, ownsSocket: false);
            var line = new List<byte>();
            var one = new byte[1];
            while (await stream.ReadAsync(one) == 1 && one[0] != (byte)'\n') line.Add(one[0]);
            Encoding.ASCII.GetString([.. line]).ShouldStartWith("CONNECT ");
            if (okLine is null) { await Task.Delay(TimeSpan.FromSeconds(30)); return; }
            await stream.WriteAsync(Encoding.ASCII.GetBytes(okLine));
            try { await guest(stream); } catch (IOException) { }
            // Then the host's close shows as the end of the stream (or a reset) on this side.
            var buffer = new byte[65536];
            try { while (await stream.ReadAsync(buffer) > 0) { } } catch (IOException) { }
            _closed.TrySetResult();
        });
    }

    public string Path { get; }

    public async Task<bool> SawCloseAsync(TimeSpan limit) => await Task.WhenAny(_closed.Task, Task.Delay(limit)) == _closed.Task;

    public ValueTask DisposeAsync()
    {
        _listener.Dispose();
        return ValueTask.CompletedTask;
    }
}
