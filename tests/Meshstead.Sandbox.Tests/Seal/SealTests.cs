// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Testcontainers.PostgreSql;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>What agent code in a workspace container can and cannot reach. Each probe carries its control.</summary>
[Collection("podman")]
public sealed class SealTests(PodmanFixture podman) : IAsyncLifetime
{
    private readonly string _prefix = podman.NewPrefix();
    private PodmanSandboxRunner _runner = null!;

    public async ValueTask InitializeAsync() => _runner = await podman.StartRunnerAsync(_prefix);
    public async ValueTask DisposeAsync() => await podman.RemoveAllAsync(_prefix);

    // ---- the engine -----------------------------------------------------------------------------------------

    [Fact]
    public async Task the_service_refuses_a_rootful_engine()
    {
        var ex = await Should.ThrowAsync<Exception>(() => StartWith(new EngineInfo(IsPodman: true, Rootless: false, true, true, true)));
        ex.ToString().ShouldContain("rootless Podman");
        // Control: the same engine, rootless, starts.
        await using var host = await StartWith(new EngineInfo(true, true, true, true, true));
    }

    [Fact]
    public async Task the_service_refuses_an_engine_that_is_not_podman()
    {
        var ex = await Should.ThrowAsync<Exception>(() => StartWith(new EngineInfo(IsPodman: false, Rootless: true, true, true, true)));
        ex.ToString().ShouldContain("rootless Podman");
        await using var host = await StartWith(new EngineInfo(true, true, true, true, true));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task the_service_refuses_an_engine_that_cannot_apply_the_memory_or_pids_limit(bool memory, bool pids)
    {
        var ex = await Should.ThrowAsync<Exception>(() => StartWith(new EngineInfo(true, true, memory, pids, true)));
        ex.ToString().ShouldContain("not delegated");
    }

    [Fact]
    public async Task the_service_stops_when_the_engine_cannot_be_reached()
    {
        var builder = SandboxHost.CreateBuilder(
            [$"--Sandbox:Token={PodmanFixture.Token}", "--Sandbox:Endpoint=unix:///nowhere/podman.sock", $"--Sandbox:Prefix={_prefix}", .. SandboxEgressArgs.For()]);
        builder.Logging.ClearProviders();
        var ex = await Should.ThrowAsync<Exception>(() => AlbaHost.For(builder, SandboxHost.Configure));
        ex.ToString().ShouldContain("can't be reached");
        ex.ToString().ShouldContain("podman.socket");
    }

    [Fact]
    public async Task a_cpu_limit_that_cannot_be_applied_is_a_warning_not_a_stop()
    {
        await using var host = await StartWith(new EngineInfo(true, true, true, true, CpuLimit: false));
        var status = await PodmanFixture.Client(host).GetFromJsonAsync<SandboxStatus>("/v1/status");
        status!.Warnings.ShouldBe(["The CPU limit is not enforced: the cpu controller is not delegated to the sandbox user."]);
        status.ImagePresent.ShouldBeTrue();
        // Control: with the cpu controller, no warning.
        await using var full = await StartWith(new EngineInfo(true, true, true, true, true));
        (await PodmanFixture.Client(full).GetFromJsonAsync<SandboxStatus>("/v1/status"))!.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task this_machine_is_rootless_podman_with_its_limits_delegated()
    {
        // The production engine check against the real engine: what every other test in this suite relies on.
        var info = await new PodmanEngineInfo(Microsoft.Extensions.Options.Options.Create(podman.Settings(_prefix))).GetAsync(CancellationToken.None);
        info.ShouldBe(new EngineInfo(true, true, true, true, info.CpuLimit));
    }

    // ---- the network ----------------------------------------------------------------------------------------

    [Fact]
    public async Task a_run_cannot_reach_postgres()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await postgres.StartAsync();
        var port = postgres.GetMappedPublicPort(5432).ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Where Postgres's published port is reachable from a container on Podman's default network:
        // host.containers.internal maps to the host under both slirp4netns (Podman 4) and pasta (Podman 5), where the
        // host's own address would be the container itself; the host's address is the slirp4netns fallback.
        string[] targets = ["host.containers.internal", OwnAddress()];

        var run = await _runner.RunAsync(new RunSpec(PodmanFixture.NewKey(), ["python3", "-c", Probe, port, .. targets], null,
            TimeSpan.FromSeconds(30), SandboxLimits.MaxOutputBytes, null), CancellationToken.None);
        run.ExitCode.ShouldNotBe(0, run.Stderr);
        run.Stdout.Trim().ShouldBeEmpty("reached from a workspace run");

        // Control: the same probe, same image, Podman's default network: at least one target answers.
        var control = await podman.Docker.Containers.CreateContainerAsync(new CreateContainerParameters
        {
            Name = $"{_prefix}-control-network",
            Image = PodmanFixture.Image,
            Cmd = ["python3", "-c", Probe, port, .. targets],
        });
        await podman.Docker.Containers.StartContainerAsync(control.ID, new ContainerStartParameters());
        var exit = await podman.Docker.Containers.WaitContainerAsync(control.ID);
        exit.StatusCode.ShouldBe(0, "the control could not reach Postgres at any target either, so this test proves nothing");
    }

    /// <summary>Tries each target (argv after the port); prints the ones that answered; exits 0 only if one did.</summary>
    private const string Probe = """
        import socket, sys
        reached = []
        for host in sys.argv[2:]:
            try:
                socket.create_connection((host, int(sys.argv[1])), 3).close()
                reached.append(host)
            except OSError as e:
                print(host, e, file=sys.stderr)
        print(" ".join(reached))
        sys.exit(0 if reached else 1)
        """;

    [Fact]
    public async Task a_run_has_only_loopback()
    {
        var run = await PodmanFixture.Bash(_runner, PodmanFixture.NewKey(), "ls /sys/class/net");
        run.ExitCode.ShouldBe(0, run.Stderr);
        run.Stdout.ShouldBe("lo\n");
    }

    // ---- the filesystem -------------------------------------------------------------------------------------

    [Fact]
    public async Task a_run_cannot_write_outside_its_workspace()
    {
        var key = PodmanFixture.NewKey();
        foreach (var path in new[] { "/x", "/usr/x", "/etc/x", "/home/x" })
        {
            var run = await PodmanFixture.Bash(_runner, key, $"touch {path}");
            run.ExitCode.ShouldNotBe(0, path);
            // Refused by the read-only root, not only by file ownership (which a run as root would get past).
            run.Stderr.ShouldContain("Read-only file system", customMessage: path);
        }
        // Control: the two places a run may write.
        foreach (var path in new[] { "/workspace/x", "/tmp/x" })
        {
            var run = await PodmanFixture.Bash(_runner, key, $"touch {path}");
            run.ExitCode.ShouldBe(0, $"{path}: {run.Stderr}");
        }
    }

    [Fact]
    public async Task a_run_is_not_root_inside_or_out()
    {
        var key = PodmanFixture.NewKey();
        (await PodmanFixture.Bash(_runner, key, "id -u")).Stdout.ShouldBe("10001\n");
        var status = (await PodmanFixture.Bash(_runner, key, "cat /proc/self/status")).Stdout;
        status.ShouldContain("CapEff:\t0000000000000000\n");
        // Every capability dropped, so not even a setuid program could gain one: the bounding set is empty.
        status.ShouldContain("CapBnd:\t0000000000000000\n");
        status.ShouldContain("NoNewPrivs:\t1\n");

        // A regression pin, no control: container uid 0 must not be host uid 0.
        var map = (await PodmanFixture.Bash(_runner, key, "cat /proc/self/uid_map")).Stdout;
        var lines = map.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(long.Parse).ToArray()).ToArray();
        lines.ShouldNotBeEmpty();
        foreach (var (inside, outside, count) in lines.Select(l => (l[0], l[1], l[2])))
            (inside == 0 && outside == 0 && count > 0).ShouldBeFalse($"uid_map maps container root to host root: {map}");
    }

    /// <summary>What the engine itself mounts in every container. Podman's read-only root adds /run and /var/tmp as tmpfs, and --init bind-mounts its init binary.</summary>
    private static readonly string[] EngineMounts =
        ["/", "/etc/hosts", "/etc/hostname", "/etc/resolv.conf", "/run/.containerenv", "/run/secrets", "/run", "/var/tmp", "/run/podman-init"];

    [Fact]
    public async Task nothing_of_the_host_or_the_core_is_mounted()
    {
        var key = PodmanFixture.NewKey();
        var sockets = await PodmanFixture.Bash(_runner, key,
            "find /run /var/run \\( -name podman.sock -o -name docker.sock \\) 2>/dev/null; true");
        sockets.Stdout.ShouldBeEmpty();
        foreach (var path in new[] { "/data", "/app", "/checkpoints" })
            (await PodmanFixture.Bash(_runner, key, $"test -e {path}")).ExitCode.ShouldBe(1, $"{path} exists");

        var mountinfo = (await PodmanFixture.Bash(_runner, key, "cat /proc/self/mountinfo")).Stdout;
        var points = mountinfo.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => Unescape(l.Split(' ')[4])).ToArray();
        points.ShouldContain("/workspace");
        var unexpected = points.Where(p => !Allowed(p)).ToArray();
        unexpected.ShouldBeEmpty("mounted, and not on the engine's own list: " + string.Join(", ", unexpected));

        static bool Allowed(string point) =>
            point is "/workspace" or "/tmp"
            || EngineMounts.Contains(point)
            || Under(point, "/proc") || Under(point, "/dev") || Under(point, "/sys");
        static bool Under(string point, string root) => point == root || point.StartsWith(root + "/", StringComparison.Ordinal);
        static string Unescape(string field) => field.Replace("\\040", " ").Replace("\\011", "\t").Replace("\\012", "\n").Replace("\\134", "\\");
    }

    [Fact]
    public async Task a_run_inherits_nothing_from_the_service()
    {
        const string token = "inherited-token-must-not-leak-0123456789";
        const string egressToken = "inherited-egress-token-must-not-leak-0123";
        Environment.SetEnvironmentVariable("Sandbox__Token", token);
        Environment.SetEnvironmentVariable("Sandbox__EgressToken", egressToken);
        Environment.SetEnvironmentVariable("MESHSTEAD_PROBE", "leak");
        try
        {
            var runner = await podman.StartRunnerAsync(_prefix);
            var env = await PodmanFixture.Bash(runner, PodmanFixture.NewKey(), "env");
            env.ExitCode.ShouldBe(0);
            env.Stdout.ShouldNotContain(token);
            env.Stdout.ShouldNotContain(egressToken);
            env.Stdout.ShouldNotContain("leak");
            env.Stdout.ShouldNotContain("Sandbox__");
        }
        finally
        {
            Environment.SetEnvironmentVariable("Sandbox__Token", null);
            Environment.SetEnvironmentVariable("Sandbox__EgressToken", null);
            Environment.SetEnvironmentVariable("MESHSTEAD_PROBE", null);
        }
    }

    [Fact]
    public async Task one_workspace_cannot_read_anothers_files()
    {
        var a = PodmanFixture.NewKey();
        var b = PodmanFixture.NewKey();
        (await PodmanFixture.Bash(_runner, a, "echo secret > secret.txt")).ExitCode.ShouldBe(0);

        var list = await PodmanFixture.Bash(_runner, b, "ls -A /workspace");
        list.ExitCode.ShouldBe(0);
        list.Stdout.ShouldBeEmpty();
        (await PodmanFixture.Bash(_runner, b, "cat /workspace/secret.txt")).ExitCode.ShouldNotBe(0);
        // Control: A reads it back.
        (await PodmanFixture.Bash(_runner, a, "cat /workspace/secret.txt")).Stdout.ShouldBe("secret\n");
    }

    // ---- the flags ------------------------------------------------------------------------------------------

    [Fact]
    public async Task the_container_is_created_with_the_seal_flags()
    {
        var key = PodmanFixture.NewKey();
        var id = await _runner.Containers.EnsureAsync(key, CancellationToken.None);
        var inspect = await podman.Docker.Containers.InspectContainerAsync(id);
        var config = inspect.Config;
        var host = inspect.HostConfig;
        var settings = podman.Settings(_prefix);
        var volume = SandboxNames.WorkspaceVolume(_prefix, key);

        inspect.Name.TrimStart('/').ShouldBe(SandboxNames.Container(_prefix, key));
        config.Image.ShouldBe(PodmanFixture.Image);
        config.Labels["meshstead.sandbox.owner"].ShouldBe(_prefix);
        config.Labels["meshstead.role"].ShouldBe("workspace");
        config.Labels["meshstead.workspace"].ShouldBe(key);

        host.NetworkMode.ShouldBe("none");
        host.Privileged.ShouldBeFalse();
        host.ReadonlyRootfs.ShouldBeTrue();
        (host.CapAdd ?? []).ShouldBeEmpty();
        // Podman reports a drop of ALL as every capability of its default set, by name.
        (host.CapDrop.Contains("ALL") || SealFlags.PodmanDefaultCapabilities.All(host.CapDrop.Contains)).ShouldBeTrue(string.Join(",", host.CapDrop));
        // No new privileges, and the pinned seccomp profile at its path in the Podman socket's folder (the runner's default,
        // and the same path as Podman sees it when the service does not run in a container).
        var folder = Path.GetDirectoryName(new Uri(podman.Endpoint).LocalPath);
        host.SecurityOpt.ShouldBe(["no-new-privileges", "seccomp=" + Path.Join(folder, SeccompProfile.Embedded.FileName)]);
        config.User.ShouldBe("10001:10001");
        host.Init.ShouldBe(true);
        config.Cmd.ShouldBe(["tail", "-f", "/dev/null"]);
        (config.Entrypoint ?? []).ShouldBeEmpty();

        // Exactly one mount: the workspace's own volume, read-write at /workspace. No bind mount, no socket.
        var mount = inspect.Mounts.ShouldHaveSingleItem();
        mount.Type.ShouldBe("volume");
        mount.Name.ShouldBe(volume);
        mount.Destination.ShouldBe("/workspace");
        mount.RW.ShouldBeTrue();
        (host.Binds ?? []).ShouldAllBe(b => b.StartsWith(volume + ":/workspace:", StringComparison.Ordinal));
        (host.Mounts ?? []).ShouldAllBe(m => m.Type == "volume" && m.Source == volume && m.Target == "/workspace");
        (host.VolumesFrom ?? []).ShouldBeEmpty();
        (host.Devices ?? []).ShouldBeEmpty();

        host.Tmpfs.Keys.ShouldBe(["/tmp"]);
        host.Tmpfs["/tmp"].Split(',').ShouldContain($"size={settings.TmpfsMb * 1024L * 1024}");
        host.Memory.ShouldBe(settings.MemoryMb * 1024L * 1024);
        host.MemorySwap.ShouldBe(host.Memory);
        host.PidsLimit.ShouldBe(settings.PidsLimit);
        host.NanoCPUs.ShouldBe((long)(settings.Cpus * 1_000_000_000));   // this machine delegates the cpu controller

        var image = await podman.Docker.Images.InspectImageAsync(PodmanFixture.Image);
        var imagePath = image.Config.Env.Single(e => e.StartsWith("PATH=", StringComparison.Ordinal));
        config.Env.Where(e => !SealFlags.IsEngineVariable(e)).Order(StringComparer.Ordinal)
            .ShouldBe(new[] { "HOME=/workspace", imagePath, "LANG=C.UTF-8", "TZ=UTC" }.Order(StringComparer.Ordinal));

        // The one function Task 4's reuse check calls agrees, and refuses each of these differences.
        var seal = _runner.Seal;
        seal.Matches(inspect, key).ShouldBeTrue();
        seal.Matches(inspect, PodmanFixture.NewKey()).ShouldBeFalse("another workspace's key");
        // Every row is tried, so a failure names each difference the seal let through.
        var letThrough = Tampered(volume, folder).Where(row =>
        {
            var copy = Copy(inspect);
            row.Item2(copy);
            return seal.Matches(copy, key);
        }).Select(row => row.Item1).ToList();
        letThrough.ShouldBeEmpty("the seal let these differences through");
    }

    private static IEnumerable<(string, Action<ContainerInspectResponse>)> Tampered(string volume, string folder) =>
    [
        ("image", i => i.Config.Image = "docker.io/library/debian:bookworm-slim"),
        ("owner label", i => i.Config.Labels["meshstead.sandbox.owner"] = "someone-else"),
        ("role label", i => i.Config.Labels["meshstead.role"] = "helper"),
        ("network", i => i.HostConfig.NetworkMode = "bridge"),
        ("host network", i => i.HostConfig.NetworkMode = "host"),
        ("privileged", i => i.HostConfig.Privileged = true),
        ("writable root", i => i.HostConfig.ReadonlyRootfs = false),
        ("a capability added", i => i.HostConfig.CapAdd = ["SYS_ADMIN"]),
        ("no capability dropped", i => i.HostConfig.CapDrop = []),
        ("one capability kept", i => i.HostConfig.CapDrop = i.HostConfig.CapDrop.Where(c => c != "SETUID").ToList()),
        ("no no-new-privileges", i => i.HostConfig.SecurityOpt = []),
        // A container made before the profile (today's code) carries no seccomp entry at all.
        ("no seccomp profile", i => i.HostConfig.SecurityOpt = ["no-new-privileges"]),
        ("another seccomp profile", i => i.HostConfig.SecurityOpt = ["no-new-privileges", $"seccomp={folder}/seccomp-0000000000000000.json"]),
        ("the same file name in another folder",
            i => i.HostConfig.SecurityOpt = ["no-new-privileges", "seccomp=/elsewhere/" + SeccompProfile.Embedded.FileName]),
        ("seccomp unconfined", i => i.HostConfig.SecurityOpt = ["no-new-privileges", "seccomp=unconfined"]),
        ("two seccomp profiles",
            i => i.HostConfig.SecurityOpt = [.. i.HostConfig.SecurityOpt, $"seccomp={folder}/seccomp-0000000000000000.json"]),
        ("root user", i => i.Config.User = "0:0"),
        ("no user", i => i.Config.User = ""),
        ("no init", i => i.HostConfig.Init = false),
        ("another command", i => i.Config.Cmd = ["sleep", "infinity"]),
        ("an entrypoint", i => i.Config.Entrypoint = ["/bin/sh"]),
        ("a second mount", i => i.Mounts = [.. i.Mounts, new MountPoint { Type = "bind", Source = "/", Destination = "/host", RW = true }]),
        ("a bind", i => i.HostConfig.Binds = [.. i.HostConfig.Binds ?? [], "/run/user/1000/podman/podman.sock:/run/podman.sock"]),
        ("a host mount", i => i.HostConfig.Mounts = [new Mount { Type = "bind", Source = "/", Target = "/host" }]),
        ("another volume", i => i.Mounts[0].Name = volume + "-other"),
        ("read-only workspace", i => i.Mounts[0].RW = false),
        ("volumes from", i => i.HostConfig.VolumesFrom = ["other"]),
        ("a device", i => i.HostConfig.Devices = [new DeviceMapping { PathOnHost = "/dev/kvm", PathInContainer = "/dev/kvm" }]),
        ("host pids", i => i.HostConfig.PidMode = "host"),
        ("host ipc", i => i.HostConfig.IpcMode = "host"),
        ("host user namespace", i => i.HostConfig.UsernsMode = "host"),
        ("another tmpfs", i => i.HostConfig.Tmpfs["/var/x"] = "size=1"),
        ("a bigger tmp", i => i.HostConfig.Tmpfs["/tmp"] = "size=999999999999,rw"),
        ("no memory limit", i => i.HostConfig.Memory = 0),
        ("swap", i => i.HostConfig.MemorySwap = i.HostConfig.Memory * 2),
        ("no pids limit", i => i.HostConfig.PidsLimit = null),
        ("more pids", i => i.HostConfig.PidsLimit = 100_000),
        ("no cpu limit", i => i.HostConfig.NanoCPUs = 0),
        ("a service variable", i => i.Config.Env = [.. i.Config.Env, "Sandbox__Token=x"]),
        ("another home", i => i.Config.Env = i.Config.Env.Select(e => e.StartsWith("HOME=", StringComparison.Ordinal) ? "HOME=/" : e).ToList()),
    ];

    private static ContainerInspectResponse Copy(ContainerInspectResponse inspect) =>
        JsonSerializer.Deserialize<ContainerInspectResponse>(JsonSerializer.Serialize(inspect))!;

    // ---- helpers --------------------------------------------------------------------------------------------

    private async Task<IAlbaHost> StartWith(EngineInfo info) =>
        await podman.StartHostAsync(_prefix, b => b.Services.Replace(ServiceDescriptor.Singleton<IEngineInfo>(new StubEngine(info))));

    private sealed class StubEngine(EngineInfo info) : IEngineInfo
    {
        public Task<EngineInfo> GetAsync(CancellationToken ct) => Task.FromResult(info);
    }

    /// <summary>This machine's own address that is not loopback (on an interface with a gateway): where a published port answers from outside.</summary>
    private static string OwnAddress()
    {
        var address = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(n => n.GetIPProperties())
            .Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
            .SelectMany(p => p.UnicastAddresses)
            .Select(u => u.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        address.ShouldNotBeNull("this machine has no non-loopback IPv4 address with a gateway");
        return address.ToString();
    }
}
