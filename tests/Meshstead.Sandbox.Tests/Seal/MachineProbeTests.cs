// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;
using Meshstead.Sandbox.Tests.Egress;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// Containers inside a person's machine, on the real harness (the agent-machine plan, Task 1): nothing in the service uses
/// this yet. Each row makes a <c>p-</c> container with <see cref="SealFlags.For"/>, patched by <see cref="MachineProbe.Patch"/>
/// where it says "machine", with its own network socket from a runner whose core is a stand-in (<see cref="FakeCore"/>), and
/// runs every command as the agent (10001). Nested images come from one tar: the pinned alpine, pulled by digest by the host's
/// engine once (that needs the network on a cold cache, as the runtime image's bases do; the rows are not gated) and copied in
/// with the engine's archive call. What the engine reports (the process list, the layer size and its query time, the
/// security options) is written to the test output as <c>FACT</c> lines, for the later tasks.
/// </summary>
[Collection("podman")]
[UnsupportedOSPlatform("windows")]
public sealed class MachineProbeTests(PodmanFixture podman) : IAsyncLifetime
{
    /// <summary>alpine:latest (3.24.4) on 2026-11-18, the manifest list.</summary>
    private const string Alpine = "docker.io/library/alpine@sha256:0f49f331d9212aff11b932863be4eb01cdf962969aa86dab7d1ee21ac6f5f52b";
    /// <summary>
    /// The nested store's driver: native overlay refuses the machine's layer, itself overlayfs, as its backing file system
    /// (<c>'overlay' is not supported over overlayfs, a mount_program is required</c>), and fuse-overlayfs needs <c>/dev/fuse</c>.
    /// </summary>
    private const string Driver = "vfs";
    private const long MiB = 1024 * 1024;
    private static readonly TimeSpan ExecLimit = TimeSpan.FromMinutes(5);
    private static readonly SemaphoreSlim AlpineGate = new(1, 1);
    private static byte[] _alpineTar;

    private readonly string _prefix = podman.NewPrefix();
    private readonly string _folder = Path.Join(Path.GetTempPath(), "mstest-" + Guid.NewGuid().ToString("N")[..8]);
    private FakeCore _core;
    private PodmanSandboxRunner _runner;

    private string MachineProfilePath => Path.Join(_folder, SeccompProfile.Machine.FileName);

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllBytes(MachineProfilePath, SeccompProfile.Machine.Bytes.ToArray());
        _core = await FakeCore.StartAsync();
        // Plain http is framed for the core only to refuse: close it unanswered (the service then answers 502). A tunnel is
        // accepted, so a CONNECT through the socket gets the service's 200.
        _core.Answer = line => line.Contains(" HTTP ", StringComparison.Ordinal) ? null : "OK\n";
        _runner = await podman.StartRunnerAsync(_prefix, configure: s => s.EgressCore = _core.Address);
    }

    public async ValueTask DisposeAsync()
    {
        await podman.RemoveAllAsync(_prefix);
        await _runner.Egress.DisposeAsync();
        await _core.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    // ----------------------------------------------------------------------------------------------------- the rows

    /// <summary>1. As the agent: the store's driver, a load, a run, and a three-step build that makes a user and chowns to it (many ids).</summary>
    [Fact]
    public async Task nested_load_run_and_build_work()
    {
        var key = PodmanFixture.NewPrivateKey();
        var id = await StartAsync(key, machine: true);

        var info = await ExecAsync(id, "podman info --format '{{.Store.GraphDriverName}} {{.Store.GraphRoot}}'");
        info.Exit.ShouldBe(0, info.Describe("podman info"));
        info.Lines.ShouldBe([$"{Driver} /var/lib/meshstead-containers/storage"], info.Describe("podman info"));

        await LoadAlpineAsync(id);
        var run = await ExecAsync(id, "podman run --rm alpine echo hi");
        run.Exit.ShouldBe(0, run.Describe("podman run --rm alpine echo hi"));
        run.Stdout.ShouldBe("hi\n", run.Describe("podman run --rm alpine echo hi"));

        var build = await ExecAsync(id, """
mkdir -p /workspace/b1 && cd /workspace/b1 && echo data > x.txt
printf 'FROM alpine\nCOPY x.txt /x.txt\nRUN mkdir /x && adduser -D app && chown app /x\n' > Dockerfile
podman build -t probe-b1 . && podman run --rm probe-b1 sh -c 'cat /x.txt; stat -c %U /x'
""");
        build.Exit.ShouldBe(0, build.Describe("podman build"));
        build.Lines.TakeLast(2).ShouldBe(["data", "app"], build.Describe("podman build"));
    }

    /// <summary>
    /// 2. A build's <c>RUN wget</c> and a nested container's <c>wget</c> go through the machine's proxy to the stand-in core, on
    /// this workspace's socket, each under a host name of its own. The run is what <c>containers.conf</c>'s <c>netns="host"</c>
    /// is for: a build's RUN steps share the machine's network namespace whatever <c>netns</c> says. Both get the caller's proxy
    /// variables from podman's own default (not <c>containers.conf</c>'s <c>http_proxy</c>).
    /// </summary>
    [Fact]
    public async Task a_nested_build_goes_through_the_proxy()
    {
        var key = PodmanFixture.NewPrivateKey();
        var id = await StartAsync(key, machine: true);
        await LoadAlpineAsync(id);

        // The core refuses plain http, so wget fails; the RUN step reports that it ran.
        var build = await ExecAsync(id, """
mkdir -p /workspace/b2 && cd /workspace/b2
printf 'FROM alpine\nRUN wget -qO- http://probe.test/ ; echo "wget ran: $?"\n' > Dockerfile
podman build --no-cache -t probe-b2 .
""");
        build.Exit.ShouldBe(0, build.Describe("podman build"));
        build.Stdout.ShouldContain("wget ran: 1", Case.Sensitive, build.Describe("podman build"));
        Preambles().ShouldContain($"{key} HTTP probe.test 80", Preambles().Count == 0 ? "the build never asked the core" : string.Join("; ", Preambles()));

        var run = await ExecAsync(id, "podman run --rm alpine sh -c 'wget -qO- http://run.probe.test/; echo \"wget ran: $?\"'");
        run.Stdout.ShouldContain("wget ran: ", Case.Sensitive, run.Describe("podman run"));
        Preambles().ShouldContain($"{key} HTTP run.probe.test 80", "a nested run never asked the core: " + run.Describe("podman run") + "\npreambles: " + string.Join("; ", Preambles()));
    }

    /// <summary>3. 2.5 GB in a 2 GB machine: the allocating process is killed, the machine runs on, and it counted. Whether a nested <c>--memory</c> is enforced is recorded.</summary>
    [Fact]
    public async Task the_outer_cap_kills_only_the_allocating_process()
    {
        var key = PodmanFixture.NewPrivateKey();
        var id = await StartAsync(key, machine: true);
        await LoadAlpineAsync(id);

        var before = PodmanSandboxRunner.OomKills((await ExecAsync(id, "cat " + PodmanSandboxRunner.MemoryEvents)).Stdout);
        before.ShouldNotBeNull();
        var hog = await ExecAsync(id, "python3 -c \"b = b'x' * (2500 << 20); print('allocated')\"");
        hog.Exit.ShouldBe(137, hog.Describe("a 2.5 GB allocation"));
        hog.Stdout.ShouldNotContain("allocated");

        (await podman.Docker.Containers.InspectContainerAsync(id)).State.Running.ShouldBe(true, "the machine went down with its process");
        var after = await ExecAsync(id, "echo alive; cat " + PodmanSandboxRunner.MemoryEvents);
        after.Lines[0].ShouldBe("alive", after.Describe("the next command"));
        PodmanSandboxRunner.OomKills(after.Stdout).ShouldBe(before + 1, after.Describe("memory.events"));

        // Recorded only, not asserted: whether a nested container's own limit is applied (on this host it is not: there is no
        // cgroup delegation inside). Enforcing it would be a good change, so it must not turn this row red.
        var nested = await ExecAsync(id, "podman run --rm --memory 300m alpine dd if=/dev/zero of=/dev/null bs=600M count=1");
        Record("nested --memory 300m with a 600 MB buffer: exit " + nested.Exit + "; stderr: " + nested.Stderr.Trim().ReplaceLineEndings(" | "));
    }

    /// <summary>4. The floors the machine keeps: bpf, io_uring and keyctl refused, no SYS_ADMIN or NET_ADMIN in its bounding set.</summary>
    [Fact]
    public async Task machine_flags_keep_the_floors()
    {
        var key = PodmanFixture.NewPrivateKey();
        var id = await StartAsync(key, machine: true);

        var probe = await ExecArgvAsync(id, ["python3", "-I", "-c", SyscallProbe.Python]);
        probe.Exit.ShouldBe(0, probe.Describe("the syscall probe"));
        var calls = SyscallProbe.Read(probe.Stdout);
        // On APPSVR2 (kernel 7.0, unprivileged_bpf_disabled=2) the kernel's own answer to this zeroed map-create is not EPERM,
        // so this line fails when the profile allows bpf (shown by mutation). A kernel whose answer is EPERM would hide that;
        // the floor is also pinned statically by SeccompProfileTests.the_machine_profile_still_refuses_the_keyring_bpf_and_the_new_mount_api.
        calls["bpf"].ShouldBe("refused EPERM", probe.Stdout);
        calls["io_uring_setup"].ShouldBe("refused ENOSYS", probe.Stdout);
        calls["keyctl"].ShouldBe("refused EPERM", probe.Stdout);
        calls["add_key"].ShouldBe("refused EPERM", probe.Stdout);
        // Control: this is the machine profile, not the pinned one (which refuses a new user namespace).
        calls["unshare"].ShouldStartWith("allowed", customMessage: probe.Stdout);

        var status = await ExecAsync(id, "grep -E '^Cap(Bnd|Eff):' /proc/self/status");
        var bounding = ulong.Parse(status.Lines.Single(l => l.StartsWith("CapBnd:", StringComparison.Ordinal))["CapBnd:".Length..].Trim(), NumberStyles.HexNumber);
        (bounding & (1UL << 21)).ShouldBe(0UL, "SYS_ADMIN (21) is in the bounding set: " + status.Stdout);
        (bounding & (1UL << 12)).ShouldBe(0UL, "NET_ADMIN (12) is in the bounding set: " + status.Stdout);
        // Control: the patch was applied (SYS_CHROOT, 18), and a command holds nothing.
        (bounding & (1UL << 18)).ShouldNotBe(0UL, "SYS_CHROOT (18) is not in the bounding set: " + status.Stdout);
        status.Lines.ShouldContain("CapEff:\t0000000000000000", status.Stdout);

        // Recorded for Task 4: whether inspect shows the unmask, and that it took effect inside (the default masks /proc/kcore with /dev/null).
        var inspect = await podman.Docker.Containers.InspectContainerAsync(id);
        Record("inspect HostConfig.SecurityOpt of a machine: [" + string.Join(", ", (inspect.HostConfig.SecurityOpt ?? []).Select(o => o.StartsWith("seccomp=", StringComparison.Ordinal) ? "seccomp=<path>" : o)) + "]; "
            + "MaskedPaths " + (inspect.HostConfig.MaskedPaths is null ? "null" : "[" + string.Join(", ", inspect.HostConfig.MaskedPaths) + "]") + "; "
            + "ReadonlyPaths " + (inspect.HostConfig.ReadonlyPaths is null ? "null" : "[" + string.Join(", ", inspect.HostConfig.ReadonlyPaths) + "]"));
        var masks = await ExecAsync(id, "grep -c ' /proc/kcore ' /proc/self/mounts");
        masks.Lines.ShouldBe(["0"], "/proc/kcore is still masked: the unmask did not apply");
    }

    /// <summary>5. A stopped private container (today's flags) starts again with its layer, and a socket folder made again while it slept.</summary>
    [Fact]
    public async Task a_stopped_private_container_starts_with_its_layer_and_a_new_socket_folder()
    {
        var key = PodmanFixture.NewPrivateKey();
        var id = await StartAsync(key, machine: false);
        var touch = await ExecAsync(id, "sudo -n touch /usr/local/kept && echo done");
        touch.Lines.ShouldBe(["done"], touch.Describe("sudo touch"));

        await podman.Docker.Containers.StopContainerAsync(id, new ContainerStopParameters { WaitBeforeKillSeconds = 5 });
        (await podman.Docker.Containers.InspectContainerAsync(id)).State.Running.ShouldBe(false);
        await _runner.Egress.CloseAsync(key);
        Directory.Exists(_runner.Egress.HostFolder(key)).ShouldBeFalse("control: the socket folder is gone while it sleeps");
        await _runner.Egress.EnsureAsync(key, CancellationToken.None);
        await podman.Docker.Containers.StartContainerAsync(id, new ContainerStartParameters());
        await WaitUntilListeningAsync(id);

        var kept = await ExecAsync(id, "test -f /usr/local/kept && echo kept");
        kept.Lines.ShouldBe(["kept"], kept.Describe("the file in the layer"));
        var tunnel = await ExecAsync(id, "exec 3<>/dev/tcp/127.0.0.1/3128 && printf 'CONNECT probe.test:443 HTTP/1.1\\r\\n\\r\\n' >&3 && head -n 1 <&3");
        tunnel.Stdout.ShouldBe("HTTP/1.1 200 Connection established\r\n", tunnel.Describe("a CONNECT through the forwarder"));
        Preambles().ShouldContain($"{key} CONNECT probe.test 443");
    }

    /// <summary>6. What the engine's process list shows of an idle machine, of one with a process left running, and after a nested run.</summary>
    [Fact]
    public async Task an_idle_machine_runs_only_infrastructure()
    {
        var key = PodmanFixture.NewPrivateKey();
        var id = await StartAsync(key, machine: true);
        var forwarder = string.Join(' ', SealFlags.ForwarderCommand);
        bool IsInit(string c) => c == "/run/podman-init -- " + forwarder;

        var (titles, idle) = await ProcessesAsync(id);
        Record("ListProcessesAsync titles: [" + string.Join(", ", titles) + "]");
        Record("idle machine: " + string.Join(" | ", idle));
        idle.Count.ShouldBe(2, string.Join(" | ", idle));
        idle.Count(IsInit).ShouldBe(1, string.Join(" | ", idle));
        idle.Count(c => c == forwarder).ShouldBe(1, string.Join(" | ", idle));

        (await ExecAsync(id, "nohup sleep 600 >/dev/null 2>&1 &")).Exit.ShouldBe(0);
        var (_, busy) = await ProcessesAsync(id);
        Record("with a process left running: " + string.Join(" | ", busy));
        busy.Except(idle).ShouldBe(["sleep 600"], string.Join(" | ", busy));

        (await ExecAsync(id, "pkill -x sleep; true")).Exit.ShouldBe(0);
        await LoadAlpineAsync(id);
        var run = await ExecAsync(id, "podman run --rm alpine true && echo ran");
        run.Lines.ShouldBe(["ran"], run.Describe("a nested run"));
        // A run --rm leaves its cleanup for a moment: wait until only long-lived processes are left.
        IReadOnlyList<string> after = [];
        for (var attempt = 0; attempt < 100; attempt++)
        {
            (_, after) = await ProcessesAsync(id);
            if (after.All(c => IsInit(c) || c == forwarder || c == "podman")) break;
            await Task.Delay(200);
        }
        Record("after a nested podman run --rm: " + string.Join(" | ", after));
        after.Count(IsInit).ShouldBe(1, string.Join(" | ", after));
        after.Count(c => c == forwarder).ShouldBe(1, string.Join(" | ", after));
        // The rootless pause process (comm "podman pause"), which holds the nested user namespace: its command line is "podman".
        after.Where(c => !IsInit(c) && c != forwarder).ShouldBe(["podman"], string.Join(" | ", after));
    }

    /// <summary>7. The engine's size of the writable layer, and how long asking for it takes with 2 GB in it.</summary>
    [Fact]
    public async Task the_engine_reports_the_layer_size()
    {
        var key = PodmanFixture.NewPrivateKey();
        var id = await StartAsync(key, machine: false);
        var write = await ExecAsync(id, "sudo -n dd if=/dev/urandom of=/opt/ten bs=1M count=10 status=none && echo done");
        write.Lines.ShouldBe(["done"], write.Describe("10 MiB under /opt"));
        var (small, _) = await LayerSizeAsync(key);
        Record($"SizeRw after 10 MiB under /opt: {small} bytes");
        small.ShouldBeGreaterThanOrEqualTo(10 * MiB);

        // 2 GB (20480 files of 100 KiB, a node_modules-like count): what a full machine's layer can look like.
        var fill = await ExecAsync(id, """
sudo -n python3 -I -c '
import os
os.makedirs("/opt/big")
block = b"x" * (100 << 10)
for i in range(20480):
    with open(f"/opt/big/{i}", "wb") as f: f.write(block)
print("done")'
""");
        fill.Lines.ShouldBe(["done"], fill.Describe("2 GB under /opt"));
        await LayerSizeAsync(key);   // a first call, so the timing below is not of a cold cache
        var timings = new List<double>();
        long large = 0;
        for (var i = 0; i < 3; i++)
        {
            (large, var elapsed) = await LayerSizeAsync(key);
            timings.Add(elapsed.TotalMilliseconds);
        }
        var plain = Stopwatch.StartNew();
        await podman.Docker.Containers.ListContainersAsync(new ContainersListParameters { All = true });
        plain.Stop();
        Record($"SizeRw with 2 GB in 20480 files: {large} bytes; ListContainers(Size=true) took {string.Join(", ", timings.Select(t => t.ToString("F0", CultureInfo.InvariantCulture)))} ms; without Size {plain.Elapsed.TotalMilliseconds:F0} ms");
        large.ShouldBeGreaterThanOrEqualTo(20480 * 100 * 1024L);
    }

    /// <summary>8. Two services, both on the machine's network: the client's log holds the web service's reply.</summary>
    [Fact]
    public async Task a_two_service_compose_file_comes_up()
    {
        var key = PodmanFixture.NewPrivateKey();
        var id = await StartAsync(key, machine: true);
        await LoadAlpineAsync(id);

        var up = await ExecAsync(id, """
mkdir -p /workspace/c && cd /workspace/c
cat > compose.yaml <<'YAML'
services:
  web:
    image: docker.io/library/alpine:latest
    network_mode: host
    command: ["sh", "-c", "while true; do printf 'HTTP/1.0 200 OK\\r\\n\\r\\nweb-says-hi\\n' | nc -l -s 127.0.0.1 -p 8080; done"]
  client:
    image: docker.io/library/alpine:latest
    network_mode: host
    command: ["sh", "-c", "for i in $$(seq 100); do wget -Y off -qO- http://127.0.0.1:8080/ && exit 0; sleep 0.2; done; exit 1"]
YAML
timeout 120 podman-compose -p probe up -d
""");
        up.Exit.ShouldBe(0, up.Describe("podman-compose up -d"));
        ExecResult logs = null;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            logs = await ExecAsync(id, "podman logs probe_client_1");
            if (logs.Stdout.Contains("web-says-hi", StringComparison.Ordinal)) break;
            await Task.Delay(300);
        }
        logs.Stdout.ShouldContain("web-says-hi", Case.Sensitive, logs.Describe("the client's log"));
    }

    // ----------------------------------------------------------------------------------------------------- helpers

    /// <summary>A <c>p-</c> container made by <see cref="SealFlags.For"/> (patched when <paramref name="machine"/>), with its socket, started and listening.</summary>
    private async Task<string> StartAsync(string key, bool machine)
    {
        var image = await podman.Docker.Images.InspectImageAsync(PodmanFixture.Image);
        await _runner.Egress.EnsureAsync(key, CancellationToken.None);
        var parameters = _runner.Seal.For(key, image.Config.Env.Single(e => e.StartsWith("PATH=", StringComparison.Ordinal)), false);
        if (machine) MachineProbe.Patch(parameters, MachineProfilePath);
        var created = await podman.Docker.Containers.CreateContainerAsync(parameters);
        await podman.Docker.Containers.StartContainerAsync(created.ID, new ContainerStartParameters());
        await WaitUntilListeningAsync(created.ID);
        return created.ID;
    }

    /// <summary>Copies the pinned alpine into the container, loads it as the agent and names it <c>docker.io/library/alpine:latest</c>.</summary>
    private async Task LoadAlpineAsync(string id)
    {
        var tar = await AlpineTarAsync();
        using var archive = new MemoryStream();
        await using (var writer = new TarWriter(archive, TarEntryFormat.Pax, leaveOpen: true))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, "alpine.tar")
            {
                DataStream = new MemoryStream(tar), Uid = 10001, Gid = 10001,
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            };
            await writer.WriteEntryAsync(entry);
        }
        archive.Position = 0;
        await podman.Docker.Containers.ExtractArchiveToContainerAsync(id, new CopyToContainerParameters { Path = "/workspace" }, archive);
        var load = await ExecAsync(id, """
image=$(podman load -q -i /workspace/alpine.tar | sed -n 's/^Loaded image: //p') && podman tag "$image" docker.io/library/alpine:latest && echo loaded
""");
        load.Lines.ShouldBe(["loaded"], load.Describe("podman load"));
    }

    /// <summary>The pinned alpine as an archive, from the host's engine: pulled by digest only when it does not have it.</summary>
    private async Task<byte[]> AlpineTarAsync()
    {
        await AlpineGate.WaitAsync();
        try
        {
            if (_alpineTar is not null) return _alpineTar;
            try
            {
                await podman.Docker.Images.InspectImageAsync(Alpine);
            }
            catch (DockerImageNotFoundException)
            {
                await podman.Docker.Images.CreateImageAsync(new ImagesCreateParameters { FromImage = Alpine }, null, new Progress<JSONMessage>());
            }
            using var saved = await podman.Docker.Images.SaveImageAsync(Alpine);
            using var copy = new MemoryStream();
            await saved.CopyToAsync(copy);
            return _alpineTar = copy.ToArray();
        }
        finally
        {
            AlpineGate.Release();
        }
    }

    /// <summary>The key's container's <c>SizeRw</c> from <c>ListContainers(Size=true)</c>, and how long the call took.</summary>
    private async Task<(long Bytes, TimeSpan Elapsed)> LayerSizeAsync(string key)
    {
        var name = SandboxNames.Container(_prefix, key);
        var watch = Stopwatch.StartNew();
        var listed = await podman.Docker.Containers.ListContainersAsync(new ContainersListParameters
        {
            All = true,
            Size = true,
            Filters = new Dictionary<string, IDictionary<string, bool>> { ["name"] = new Dictionary<string, bool> { [name] = true } },
        });
        watch.Stop();
        var mine = listed.Single(c => c.Names.Any(n => n.TrimStart('/') == name));
        return (mine.SizeRw ?? -1, watch.Elapsed);
    }

    /// <summary>The engine's process list (the Docker-compatible <c>top</c>, no <c>ps</c> arguments): its titles, and each row's command.</summary>
    private async Task<(IList<string> Titles, IReadOnlyList<string> Commands)> ProcessesAsync(string id)
    {
        var top = await podman.Docker.Containers.ListProcessesAsync(id, new ContainerListProcessesParameters());
        var column = top.Titles.IndexOf("CMD") is var i and >= 0 ? i : top.Titles.IndexOf("COMMAND");
        column.ShouldBeGreaterThanOrEqualTo(0, "no command column in " + string.Join(", ", top.Titles));
        return (top.Titles, top.Processes.Select(p => p[column]).ToList());
    }

    /// <summary>Each preamble the stand-in core was sent, without its version and token: <c>key KIND host port</c>.</summary>
    private List<string> Preambles() =>
        [.. _core.Preambles.Select(p => string.Join(' ', p.TrimEnd('\n').Split(' ').Skip(2)))];

    private static void Record(string text) => TestContext.Current.TestOutputHelper?.WriteLine("FACT " + text);

    private async Task WaitUntilListeningAsync(string id)
    {
        var last = "";
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var listening = await ExecArgvAsync(id, ["cat", "/proc/net/tcp"]);
            last = listening.Stdout;
            if (last.Contains(":0C38 ", StringComparison.Ordinal)) return;
            await Task.Delay(100);
        }
        throw new TimeoutException("The forwarder never listened on 3128. " + last);
    }

    private Task<ExecResult> ExecAsync(string id, string script) => ExecArgvAsync(id, ["bash", "--noprofile", "--norc", "-c", script]);

    private async Task<ExecResult> ExecArgvAsync(string id, IList<string> argv)
    {
        using var limit = new CancellationTokenSource(ExecLimit);
        var exec = await podman.Docker.Exec.CreateContainerExecAsync(id, new ContainerExecCreateParameters
        {
            AttachStdout = true,
            AttachStderr = true,
            User = SealFlags.User,
            WorkingDir = SealFlags.WorkspacePath,
            Cmd = argv,
        }, limit.Token);
        string stdout, stderr;
        using (var stream = await podman.Docker.Exec.StartContainerExecAsync(exec.ID, new ContainerExecStartParameters(), limit.Token))
            (stdout, stderr) = await stream.ReadOutputToEndAsync(limit.Token);
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var inspect = await podman.Docker.Exec.InspectContainerExecAsync(exec.ID, limit.Token);
            if (!inspect.Running) return new ExecResult(inspect.ExitCode ?? -1, stdout, stderr);
            await Task.Delay(50, limit.Token);
        }
        throw new TimeoutException("The exec did not end.");
    }

    private sealed record ExecResult(long Exit, string Stdout, string Stderr)
    {
        /// <summary>Stdout's lines, trimmed, without the empty ones.</summary>
        public string[] Lines => Stdout.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        public string Describe(string what) =>
            new StringBuilder().Append(what).Append(": exit ").Append(Exit)
                .Append("\n--- stdout ---\n").Append(Tail(Stdout)).Append("\n--- stderr ---\n").Append(Tail(Stderr)).ToString();

        private static string Tail(string text) => text.Length <= 4000 ? text : "..." + text[^4000..];
    }
}
