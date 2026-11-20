// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Docker.DotNet.Models;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// The runtime image's network forwarder, on real Podman. Each row makes a container by hand from a shared workspace's
/// seal flags (no network, read-only root, every capability dropped, the pinned seccomp profile, 10001:10001, the
/// forwarder as its command, run as the seal runs it) with a temporary folder bound read-only at /run/meshstead. A stub listener in this
/// process stands in for the sandbox service's socket there. Clients are python3 processes run inside the container as
/// 10001, the only place 127.0.0.1:3128 exists.
/// </summary>
[Collection("podman")]
[UnsupportedOSPlatform("windows")]
public sealed class ForwarderTests(PodmanFixture podman) : IAsyncLifetime
{
    private const string Libexec = "/usr/local/libexec/meshstead";
    private const string Sentence = "the workspace's network relay isn't running";

    private readonly string _prefix = podman.NewPrefix();
    private readonly string _folder = Path.Join(Path.GetTempPath(), "mstest-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<Stub> _stubs = [];
    private ContainerSandboxRunner _runner = null!;

    private string SocketPath => Path.Join(_folder, "egress.sock");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        File.SetUnixFileMode(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        _runner = await podman.StartRunnerAsync(_prefix);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var stub in _stubs) await stub.DisposeAsync();
        await podman.RemoveAllAsync(_prefix);
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    // ---- the image ------------------------------------------------------------------------------------------

    [Fact]
    public async Task the_image_carries_the_forwarder_and_says_so()
    {
        var image = await podman.Docker.Images.InspectImageAsync(PodmanFixture.Image);
        image.Config.Labels["meshstead.egress-forwarder"].ShouldBe("1");
    }

    [Fact]
    public async Task the_forwarder_file_is_root_owned_and_not_writable_by_10001()
    {
        var id = await StartForwarderAsync();
        // The read-only root would refuse a write whoever owns the file, so the owner and the mode are read, not only tried.
        var (exit, stdout, stderr) = await ExecAsync(id, SealFlags.User, ["python3", "-I", "-c", """
            import os, stat
            file = "/usr/local/libexec/meshstead/egress.py"
            link = "/usr/local/libexec/meshstead/meshstead-egress"
            st = os.stat(file)
            print("file", st.st_uid, st.st_gid, oct(stat.S_IMODE(st.st_mode)))
            lt = os.lstat(link)
            print("link", lt.st_uid, lt.st_gid, os.readlink(link))
            # Every folder above the files: root-owned, and writable by nobody else.
            folder = os.path.dirname(file)
            while True:
                ft = os.stat(folder)
                print("folder", folder, ft.st_uid, bool(ft.st_mode & 0o022))
                if folder == "/":
                    break
                folder = os.path.dirname(folder)
            print("agent can write", os.access(file, os.W_OK), os.access(os.path.dirname(file), os.W_OK))
            print("whoami", os.getuid())
            """]);
        exit.ShouldBe(0, stderr);
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.ShouldContain("file 0 0 0o444");
        lines.ShouldContain("link 0 0 /usr/bin/python3");
        lines.Where(l => l.StartsWith("folder ", StringComparison.Ordinal)).ShouldAllBe(l => l.EndsWith(" 0 False", StringComparison.Ordinal), stdout);
        lines.ShouldContain("agent can write False False");
        lines.ShouldContain("whoami 10001");
    }

    [Fact]
    public async Task a_symlinked_python_finds_its_standard_library()
    {
        var id = await StartForwarderAsync();
        // The symlink is not where python3 lives: it must still find its standard library with the seal's own flags (the
        // forwarder's command, its script replaced by this one), isolated and with no site, so no .pth file runs in it.
        var (exit, stdout, stderr) = await ExecAsync(id, SealFlags.User, [.. SealFlags.ForwarderCommand.SkipLast(1), "-c", """
            import sys, os, socket, selectors, time, encodings, collections
            link = "/usr/local/libexec/meshstead/meshstead-egress"
            print("symlink", os.path.islink(link), os.path.realpath(link).startswith("/usr/bin/python3"))
            print("isolated", sys.flags.isolated, "no site", sys.flags.no_site, "site", "site" in sys.modules,
                "stdlib", os.path.dirname(os.__file__).startswith("/usr/lib/python3"))
            """]);
        exit.ShouldBe(0, stderr);
        // Run through the link, and the link is a symlink to python3 (a wrapper script that execs python would find the
        // library too, and would give the process python's name).
        stdout.Trim().ShouldBe("symlink True True\nisolated 1 no site 1 site False stdlib True");
        SealFlags.ForwarderCommand[0].ShouldBe($"{Libexec}/meshstead-egress");
        SealFlags.ForwarderCommand[^1].ShouldBe($"{Libexec}/egress.py");
    }

    // ---- what it relays ---------------------------------------------------------------------------------------

    [Fact]
    public async Task the_forwarder_relays_bytes_to_the_socket_unchanged()
    {
        var reply = RandomNumberGenerator.GetBytes(700_000);
        var stub = StartStub(async socket =>
        {
            using var received = new MemoryStream();
            var buffer = new byte[65536];
            int n;
            while ((n = await socket.ReceiveAsync(buffer)) > 0) received.Write(buffer, 0, n);
            // What the stub saw, then its own bytes: the client sends first, shuts down its sending, and reads to the end.
            await SendAllAsync(socket, SHA256.HashData(received.ToArray()));
            await SendAllAsync(socket, reply);
            socket.Shutdown(SocketShutdown.Send);
        });
        var id = await StartForwarderAsync();

        var (exit, stdout, stderr) = await ExecAsync(id, SealFlags.User, ["python3", "-I", "-c", """
            import hashlib, os, socket, threading
            data = os.urandom(1_000_000)
            s = socket.create_connection(("127.0.0.1", 3128), timeout=30)
            def send():
                s.sendall(data)
                s.shutdown(socket.SHUT_WR)
            t = threading.Thread(target=send)
            t.start()
            buf = bytearray()
            while True:
                chunk = s.recv(65536)
                if not chunk:
                    break
                buf += chunk
            t.join()
            print("sent", hashlib.sha256(data).hexdigest())
            print("stub", bytes(buf[:32]).hex())
            print("got", hashlib.sha256(bytes(buf[32:])).hexdigest(), len(buf) - 32)
            """]);
        exit.ShouldBe(0, stderr);
        var fields = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' ')).ToDictionary(p => p[0], p => p[1..]);
        // Both directions: what the stub received is what the client sent, and what the client received is what the stub sent.
        fields["stub"][0].ShouldBe(fields["sent"][0]);
        fields["got"][0].ShouldBe(Convert.ToHexStringLower(SHA256.HashData(reply)));
        fields["got"][1].ShouldBe(reply.Length.ToString());
        stub.Accepted.ShouldBe(1);
    }

    [Fact]
    public async Task the_forwarder_answers_503_when_the_socket_is_missing()
    {
        var id = await StartForwarderAsync();
        File.Exists(SocketPath).ShouldBeFalse();

        var (exit, stdout, stderr) = await ExecAsync(id, SealFlags.User, ["python3", "-I", "-c", ConnectRequest]);
        exit.ShouldBe(0, stderr);
        stdout.ShouldStartWith("HTTP/1.1 503 Service Unavailable\r\n");
        stdout.ShouldContain("Content-Type: text/plain\r\n");
        stdout.ShouldContain("Connection: close\r\n");
        stdout.ShouldEndWith("\r\n\r\n" + Sentence);

        // Control: the same request, once the socket is there, is relayed (the stub answers it) and gets no 503.
        StartStub(async socket =>
        {
            var buffer = new byte[4096];
            await socket.ReceiveAsync(buffer);
            await SendAllAsync(socket, "HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray());
            socket.Shutdown(SocketShutdown.Send);
        });
        (exit, stdout, stderr) = await ExecAsync(id, SealFlags.User, ["python3", "-I", "-c", ConnectRequest]);
        exit.ShouldBe(0, stderr);
        stdout.ShouldBe("HTTP/1.1 200 Connection established\r\n\r\n");
    }

    // ---- where it listens, and what it is -----------------------------------------------------------------------

    [Fact]
    public async Task the_forwarder_listens_on_loopback_only()
    {
        var id = await StartForwarderAsync();
        // 3128 is 0C38. A listener on every address is 00000000:0C38 (or [::]:0C38); loopback is 0100007F:0C38.
        var (exit, stdout, stderr) = await ExecAsync(id, SealFlags.User, ["sh", "-c", "cat /proc/net/tcp /proc/net/tcp6"]);
        exit.ShouldBe(0, stderr);
        var listening = stdout.Split('\n').Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(f => f.Length > 3 && f[3] == "0A").Select(f => f[1]).ToList();
        listening.ShouldBe(["0100007F:0C38"]);
    }

    [Fact]
    public async Task pkill_python_does_not_stop_the_forwarder()
    {
        StartStub(Echo);
        var id = await StartForwarderAsync();

        // A python process of the agent's own, started and left running: the control that the pkill below does kill python.
        var (exit, _, stderr) = await ExecAsync(id, SealFlags.User, ["sh", "-c",
            "python3 -I -c 'import time; time.sleep(120)' </dev/null >/dev/null 2>&1 &"]);
        exit.ShouldBe(0, stderr);
        // The patterns are written pyth[o]n so that they do not match this shell's own command line, which pkill -f reads: they
        // match exactly what pkill python and pkill -f python match everywhere else.
        (exit, var stdout, stderr) = await ExecAsync(id, SealFlags.User, ["sh", "-c", """
            sleep 1
            echo "before=$(pgrep -c -x 'pytho[n]3')"
            pkill 'pyth[o]n'; echo "pkill=$?"
            pkill -f 'pyth[o]n'; echo "pkill-f=$?"
            pkill -9 -f 'pyth[o]n3'; echo "pkill-9-f=$?"
            sleep 1
            echo "after=$(pgrep -c -x 'pytho[n]3')"
            """]);
        exit.ShouldBe(0, stderr);
        // The control python3 was running, matched by `pkill python` (0), and is gone; nothing else matched afterwards.
        stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).ShouldBe(["before=1", "pkill=0", "pkill-f=1", "pkill-9-f=1", "after=0"], stdout);

        // The forwarder is still there, and still relays.
        (exit, stdout, stderr) = await ExecAsync(id, SealFlags.User, ["python3", "-I", "-c", FindForwarder + EchoOnce]);
        exit.ShouldBe(0, stderr);
        stdout.ShouldBe("echoed ping\n");
    }

    [Fact]
    public async Task the_forwarder_uses_one_thread_whatever_its_connections()
    {
        var stub = StartStub(Echo);
        var id = await StartForwarderAsync();

        // 64 connections open at once, each proved live by an echo through the forwarder and the stub, then its threads.
        var (exit, stdout, stderr) = await ExecAsync(id, SealFlags.User, ["python3", "-I", "-c", FindForwarder + """
            socks = []
            for i in range(64):
                s = socket.create_connection(("127.0.0.1", 3128), timeout=10)
                s.sendall(b"x")
                assert s.recv(1) == b"x"
                socks.append(s)
            threads = [l for l in open(f"/proc/{pid}/status") if l.startswith("Threads:")][0].split()[1]
            print("open", len(socks), "threads", threads)
            """]);
        exit.ShouldBe(0, stderr);
        stdout.Trim().ShouldBe("open 64 threads 1");
        stub.Accepted.ShouldBe(64);
    }

    [Fact]
    public async Task the_forwarder_closes_the_65th_connection_and_frees_a_slot_when_one_ends()
    {
        StartStub(Echo);
        var id = await StartForwarderAsync();

        var (exit, stdout, stderr) = await ExecAsync(id, SealFlags.User, ["python3", "-I", "-c", """
            import socket
            def echo(s):
                s.sendall(b"x")
                try:
                    return s.recv(1)
                except ConnectionResetError:
                    return b""
            socks = []
            for i in range(64):
                s = socket.create_connection(("127.0.0.1", 3128), timeout=10)
                assert echo(s) == b"x"
                socks.append(s)
            extra = socket.create_connection(("127.0.0.1", 3128), timeout=10)
            print("65th", echo(extra))
            # The first 64 are untouched, and a slot freed by one closing is usable at once.
            print("first", echo(socks[0]))
            socks.pop().close()
            import time
            time.sleep(0.5)
            again = socket.create_connection(("127.0.0.1", 3128), timeout=10)
            print("again", echo(again))
            """]);
        exit.ShouldBe(0, stderr);
        stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).ShouldBe(["65th b''", "first b'x'", "again b'x'"], stdout);
    }

    [Fact]
    public async Task the_forwarder_exits_non_zero_when_it_cannot_bind()
    {
        var id = await StartForwarderAsync();
        // The container's own forwarder holds 3128: a second one cannot listen, and says so on stderr.
        var (exit, stdout, stderr) = await ExecAsync(id, SealFlags.User, [.. SealFlags.ForwarderCommand]);
        exit.ShouldBe(1);
        stdout.ShouldBeEmpty();
        stderr.ShouldContain("cannot listen on 127.0.0.1:3128");
    }

    /// <summary>
    /// The two variables a microVM's guest agent starts the forwarder with. Given a listener (<c>MESHSTEAD_EGRESS_LISTEN_FD</c>), it
    /// serves that one and binds nothing: here the container's command binds 3128 and hands it over, so a forwarder that bound the port
    /// itself would fail and exit. With <c>MESHSTEAD_EGRESS_VSOCK</c> it relays over vsock and never opens the socket file; a container
    /// has no vsock host, so that is a 503 and the stub is never reached. Control: the same handed forwarder without the vsock
    /// variable relays to the stub.
    /// </summary>
    [Fact]
    public async Task a_handed_listener_is_served_and_the_vsock_option_replaces_the_socket_file()
    {
        var stub = StartStub(async socket =>
        {
            var buffer = new byte[4096];
            await socket.ReceiveAsync(buffer);
            await SendAllAsync(socket, "HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray());
            socket.Shutdown(SocketShutdown.Send);
        });

        var overVsock = await StartHandedForwarderAsync(vsock: true);
        var (exit, stdout, stderr) = await ExecAsync(overVsock, SealFlags.User, ["python3", "-I", "-c", ConnectRequest]);
        exit.ShouldBe(0, stderr);
        stdout.ShouldStartWith("HTTP/1.1 503 Service Unavailable\r\n");
        stdout.ShouldEndWith("\r\n\r\n" + Sentence);
        stub.Accepted.ShouldBe(0, "the forwarder opened the socket file although it was told to relay over vsock");

        var plain = await StartHandedForwarderAsync(vsock: false);
        (exit, stdout, stderr) = await ExecAsync(plain, SealFlags.User, ["python3", "-I", "-c", ConnectRequest]);
        exit.ShouldBe(0, stderr);
        stdout.ShouldBe("HTTP/1.1 200 Connection established\r\n\r\n", "control: the handed forwarder did not relay to the socket file");
        stub.Accepted.ShouldBe(1);
    }

    // ---- by hand ------------------------------------------------------------------------------------------------

    /// <summary>A client that sends a CONNECT head, as a proxy client does, and prints everything it reads until the end.</summary>
    private const string ConnectRequest = """
        import socket, sys
        s = socket.create_connection(("127.0.0.1", 3128), timeout=15)
        s.sendall(b"CONNECT example.com:443 HTTP/1.1\r\nHost: example.com:443\r\n\r\n")
        buf = b""
        while True:
            chunk = s.recv(4096)
            if not chunk:
                break
            buf += chunk
        sys.stdout.write(buf.decode("latin-1"))
        """;

    /// <summary>Starts a client script with the forwarder's pid in <c>pid</c>, found by its process name.</summary>
    private const string FindForwarder = """
        import os, socket
        pid = next(p for p in os.listdir("/proc") if p.isdigit() and open(f"/proc/{p}/comm").read().strip() == "meshstead-egres")

        """;

    private const string EchoOnce = """
        s = socket.create_connection(("127.0.0.1", 3128), timeout=10)
        s.sendall(b"ping")
        print("echoed", s.recv(4).decode())
        """;

    /// <summary>A container made from a shared workspace's seal flags, its command the forwarder, with the test's folder read-only at /run/meshstead.</summary>
    private async Task<string> StartForwarderAsync()
    {
        var image = await podman.Docker.Images.InspectImageAsync(PodmanFixture.Image);
        var parameters = _runner.Seal.For(PodmanFixture.NewKey(), image.Config.Env.Single(e => e.StartsWith("PATH=", StringComparison.Ordinal)), false, true);
        parameters.Name = $"{_prefix}-fwd-{Guid.NewGuid():N}";
        // No owner label: the runner's own clean-up would take this for one of its containers.
        parameters.Labels = new Dictionary<string, string>();
        parameters.Cmd.ShouldBe(SealFlags.ForwarderCommand);
        parameters.HostConfig.Mounts = [new Mount { Type = "bind", Source = _folder, Target = "/run/meshstead", ReadOnly = true }];
        var created = await podman.Docker.Containers.CreateContainerAsync(parameters);
        await podman.Docker.Containers.StartContainerAsync(created.ID, new ContainerStartParameters());
        await WaitUntilListeningAsync(created.ID);
        return created.ID;
    }

    /// <summary>
    /// A forwarder container whose command, as the seal's user, binds 127.0.0.1:3128, hands the listener over as descriptor 3 and
    /// becomes the forwarder with only the guest agent's variables (the vsock one when <paramref name="vsock"/>).
    /// </summary>
    private async Task<string> StartHandedForwarderAsync(bool vsock)
    {
        var image = await podman.Docker.Images.InspectImageAsync(PodmanFixture.Image);
        var parameters = _runner.Seal.For(PodmanFixture.NewKey(), image.Config.Env.Single(e => e.StartsWith("PATH=", StringComparison.Ordinal)), false, true);
        parameters.Name = $"{_prefix}-fwd-{Guid.NewGuid():N}";
        parameters.Labels = new Dictionary<string, string>();
        var env = vsock ? "\"MESHSTEAD_EGRESS_LISTEN_FD\": \"3\", \"MESHSTEAD_EGRESS_VSOCK\": \"2:3128\"" : "\"MESHSTEAD_EGRESS_LISTEN_FD\": \"3\"";
        parameters.Cmd = ["python3", "-I", "-c", $$"""
            import os, socket
            s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            s.bind(("127.0.0.1", 3128))
            s.listen(128)
            fd = s.detach()
            if fd != 3:
                os.dup2(fd, 3)
                os.close(fd)
            os.set_inheritable(3, True)
            os.execve("{{SealFlags.ForwarderCommand[0]}}", ["meshstead-egress", *{{"[" + string.Join(", ", SealFlags.ForwarderCommand.Skip(1).Select(a => $"\"{a}\"")) + "]"}}], { {{env}} })
            """];
        parameters.HostConfig.Mounts = [new Mount { Type = "bind", Source = _folder, Target = "/run/meshstead", ReadOnly = true }];
        var created = await podman.Docker.Containers.CreateContainerAsync(parameters);
        await podman.Docker.Containers.StartContainerAsync(created.ID, new ContainerStartParameters());
        await WaitUntilListeningAsync(created.ID);
        return created.ID;
    }

    private async Task WaitUntilListeningAsync(string id)
    {
        string last = "";
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var inspect = await podman.Docker.Containers.InspectContainerAsync(id);
            if (inspect.State.Running != true)
            {
                var logs = await podman.Docker.Containers.GetContainerLogsAsync(id, new ContainerLogsParameters { ShowStdout = true, ShowStderr = true }, CancellationToken.None);
                var (so, se) = await logs.ReadOutputToEndAsync(CancellationToken.None);
                throw new InvalidOperationException($"The forwarder container ended (exit {inspect.State.ExitCode}): {so}{se}");
            }
            var (_, stdout, _) = await ExecAsync(id, SealFlags.User, ["sh", "-c", "cat /proc/net/tcp /proc/net/tcp6 2>&1"]);
            last = stdout;
            if (stdout.Contains(":0C38 ", StringComparison.Ordinal)) return;
            await Task.Delay(100);
        }
        throw new TimeoutException("The forwarder never listened on 3128. " + last);
    }

    private async Task<(long Exit, string Stdout, string Stderr)> ExecAsync(string id, string user, IList<string> argv)
    {
        var exec = await podman.Docker.Exec.CreateContainerExecAsync(id, new ContainerExecCreateParameters
        {
            AttachStdout = true,
            AttachStderr = true,
            User = user,
            Cmd = argv,
        });
        string stdout, stderr;
        using (var stream = await podman.Docker.Exec.StartContainerExecAsync(exec.ID, new ContainerExecStartParameters()))
            (stdout, stderr) = await stream.ReadOutputToEndAsync(CancellationToken.None);
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var inspect = await podman.Docker.Exec.InspectContainerExecAsync(exec.ID);
            if (!inspect.Running) return (inspect.ExitCode ?? -1, stdout, stderr);
            await Task.Delay(50);
        }
        throw new TimeoutException("The exec did not end.");
    }

    private Stub StartStub(Func<Socket, Task> serve)
    {
        var stub = new Stub(SocketPath, serve);
        _stubs.Add(stub);
        return stub;
    }

    /// <summary>Writes back what it reads, and ends its sending when the client ends its own.</summary>
    private static async Task Echo(Socket socket)
    {
        var buffer = new byte[65536];
        int n;
        while ((n = await socket.ReceiveAsync(buffer)) > 0) await SendAllAsync(socket, buffer.AsMemory(0, n).ToArray());
        socket.Shutdown(SocketShutdown.Send);
    }

    private static async Task SendAllAsync(Socket socket, byte[] bytes)
    {
        for (var sent = 0; sent < bytes.Length;) sent += await socket.SendAsync(bytes.AsMemory(sent));
    }

    /// <summary>
    /// A unix listener at the socket's path, mode 0666 as the service makes it, standing in for the sandbox service. It
    /// serves each accepted connection with the given function and counts them.
    /// </summary>
    private sealed class Stub : IAsyncDisposable
    {
        private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Socket> _accepted = [];
        private readonly Task _loop;
        private readonly string _path;
        private int _count;

        public Stub(string path, Func<Socket, Task> serve)
        {
            _path = path;
            _listener.Bind(new UnixDomainSocketEndPoint(path));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite
                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
            _listener.Listen(128);
            _loop = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var socket = await _listener.AcceptAsync(_stop.Token);
                        lock (_accepted) _accepted.Add(socket);
                        Interlocked.Increment(ref _count);
                        _ = Task.Run(async () =>
                        {
                            try { await serve(socket); }
                            catch (Exception e) when (e is SocketException or ObjectDisposedException or IOException) { }
                        });
                    }
                }
                catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) { }
            });
        }

        public int Accepted => Volatile.Read(ref _count);

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Dispose();
            await _loop;
            lock (_accepted) foreach (var socket in _accepted) socket.Dispose();
            if (File.Exists(_path)) File.Delete(_path);
        }
    }
}
