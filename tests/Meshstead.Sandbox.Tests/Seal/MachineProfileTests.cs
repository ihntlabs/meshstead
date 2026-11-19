// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;
using Meshstead.Sandbox.Tests.Egress;
using Meshstead.TestSupport;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// The <see cref="SealProfile.Machine"/> profile through the product's own path (the agent-machine plan, Task 4), on real rootless Podman:
/// a person's key with the container flag <c>n=1</c> (what the core sends for an agent an admin ticked) gets a machine that runs nested
/// containers, keeps its floors, and goes back to the normal seal when the flag is turned off. Every command runs as the agent, through
/// the runner (<see cref="PodmanFixture.Bash"/>). Nested images are the pinned alpine (<see cref="PinnedAlpine"/>). The idle time passes
/// on <see cref="ManualTimeProvider"/>, and <see cref="WorkspaceContainers.ReapIdleAsync"/> is called directly.
/// </summary>
[Collection("podman")]
[UnsupportedOSPlatform("windows")]
public sealed class MachineProfileTests(PodmanFixture podman) : IAsyncLifetime
{
    private const long MiB = 1024 * 1024;
    private readonly string _prefix = podman.NewPrefix();
    private readonly ManualTimeProvider _clock = new();
    private FakeCore _core;
    private PodmanSandboxRunner _runner;

    private TimeSpan PastIdle => TimeSpan.FromSeconds(podman.Settings(_prefix).IdleSeconds + 1);

    public async ValueTask InitializeAsync()
    {
        _core = await FakeCore.StartAsync();
        // Plain http is refused unanswered; a tunnel is accepted, so a CONNECT through the socket gets the service's 200.
        _core.Answer = line => line.Contains(" HTTP ", StringComparison.Ordinal) ? null : "OK\n";
        _runner = await podman.StartRunnerAsync(_prefix, time: _clock, configure: s => s.EgressCore = _core.Address);
    }

    public async ValueTask DisposeAsync()
    {
        await podman.RemoveAllAsync(_prefix);
        await _runner.Egress.DisposeAsync();
        await _core.DisposeAsync();
    }

    // ---- 1. nested containers --------------------------------------------------------------------------------

    /// <summary>Task 1 row 1 through <see cref="WorkspaceContainers.EnsureAsync"/> with <c>n=1</c>: the store's driver, a load, a run and a build that makes a user and chowns to it.</summary>
    [Fact]
    public async Task a_machine_runs_nested_containers()
    {
        var key = await MachineAsync();
        var info = await Run(key, "podman info --format '{{.Store.GraphDriverName}} {{.Store.GraphRoot}}'");
        info.Stdout.ShouldBe("vfs /var/lib/meshstead-containers/storage\n", Describe(info));

        await LoadAlpineAsync(key);
        var run = await Run(key, "podman run --rm alpine echo hi");
        run.Stdout.ShouldBe("hi\n", Describe(run));

        var build = await Run(key, """
mkdir -p /workspace/b1 && cd /workspace/b1 && echo data > x.txt
printf 'FROM alpine\nCOPY x.txt /x.txt\nRUN mkdir /x && adduser -D app && chown app /x\n' > Dockerfile
podman build -q -t probe-b1 . >/dev/null && podman run --rm probe-b1 sh -c 'cat /x.txt; stat -c %U /x'
""");
        build.ExitCode.ShouldBe(0, Describe(build));
        build.Stdout.ShouldBe("data\napp\n", Describe(build));

        var container = await OnlyContainer(key);
        container.Labels[SealFlags.MachineLabel].ShouldBe("n=1");
        _runner.Seal.Difference(await Inspect(container.ID), key, true).ShouldBeNull();
    }

    /// <summary>
    /// After a nested run, only the rootless pause process is left: the machine still sleeps when idle. Woken, its nested image is still in
    /// the store and runs (podman's run root is on the <c>/tmp</c> tmpfs, which the stop emptied). A nested container still running keeps
    /// it awake.
    /// </summary>
    [Fact]
    public async Task a_woken_machine_runs_a_nested_image()
    {
        var key = await MachineAsync();
        await LoadAlpineAsync(key);
        (await Run(key, "podman run --rm alpine true && echo ran")).Stdout.ShouldBe("ran\n");
        var id = (await OnlyContainer(key)).ID;

        // A run --rm leaves its cleanup for a moment; then the pause process alone must not keep the machine awake.
        var slept = false;
        for (var attempt = 0; attempt < 50 && !slept; attempt++)
        {
            _clock.Advance(PastIdle);
            slept = await _runner.Containers.ReapIdleAsync(CancellationToken.None) == 1;
            if (!slept) await Task.Delay(200);
        }
        slept.ShouldBeTrue("a machine with only the rootless pause process left never went to sleep");
        (await Inspect(id)).State.Running.ShouldBeFalse();

        var woken = await Run(key, "podman images --format '{{.Repository}}:{{.Tag}}' | grep -x docker.io/library/alpine:latest && podman run --rm alpine echo hi");
        woken.Stdout.ShouldBe("docker.io/library/alpine:latest\nhi\n", Describe(woken));
        (await OnlyContainer(key)).ID.ShouldBe(id, "the machine was replaced, not woken");

        // A nested container still running is the machine's work: it stays up.
        (await Run(key, "podman run -d --name stays alpine sleep 600 >/dev/null && echo started")).Stdout.ShouldBe("started\n");
        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(0, "a machine with a nested container running went to sleep");
        (await Inspect(id)).State.Running.ShouldBeTrue();
    }

    // ---- 2. the floors ---------------------------------------------------------------------------------------

    [Fact]
    public async Task a_machine_keeps_the_floors()
    {
        var key = await MachineAsync();
        var id = (await OnlyContainer(key)).ID;

        // Task 1 row 4: the keyring, bpf and io_uring are refused; a new user namespace is not (control: this is the machine profile).
        var probe = await PodmanFixture.Bash(_runner, key, "python3 -I -", 60, stdin: SyscallProbe.Python);
        probe.ExitCode.ShouldBe(0, Describe(probe));
        var calls = SyscallProbe.Read(probe.Stdout);
        calls["bpf"].ShouldBe("refused EPERM", probe.Stdout);
        calls["io_uring_setup"].ShouldBe("refused ENOSYS", probe.Stdout);
        calls["keyctl"].ShouldBe("refused EPERM", probe.Stdout);
        calls["add_key"].ShouldBe("refused EPERM", probe.Stdout);
        calls["unshare"].ShouldStartWith("allowed", customMessage: probe.Stdout);

        // No SYS_ADMIN or NET_ADMIN in the bounding set, as the agent or through sudo; SYS_CHROOT is (control); a command holds nothing.
        foreach (var who in new[] { "", "sudo -n " })
        {
            var status = await Run(key, who + "grep -E '^Cap(Bnd|Eff):' /proc/self/status");
            var bounding = ulong.Parse(status.Stdout.Split('\n').Single(l => l.StartsWith("CapBnd:", StringComparison.Ordinal))["CapBnd:".Length..].Trim(), NumberStyles.HexNumber);
            (bounding & (1UL << 21)).ShouldBe(0UL, who + "SYS_ADMIN (21) is in the bounding set: " + status.Stdout);
            (bounding & (1UL << 12)).ShouldBe(0UL, who + "NET_ADMIN (12) is in the bounding set: " + status.Stdout);
            (bounding & (1UL << 18)).ShouldNotBe(0UL, who + "SYS_CHROOT (18) is not in the bounding set: " + status.Stdout);
            if (who == "") status.Stdout.ShouldContain("CapEff:\t0000000000000000", Case.Sensitive, status.Stdout);
        }

        // It cannot raise its own memory limit: not from a new user, mount and cgroup namespace (the namespace's root files are not its to
        // write), and the limit is the one it was made with. Root (through sudo) may not map itself as root in a new namespace (no
        // SETFCAP), so its namespace is made without a mapping.
        var memoryMax = (MiB * podman.Settings(_prefix).MemoryMb).ToString(CultureInfo.InvariantCulture);
        foreach (var who in new[] { "unshare -UrmC", "sudo -n unshare -UmC" })
        {
            var raise = await Run(key, who + " sh -c 'mount -t cgroup2 none /mnt && echo max > /mnt/memory.max && echo RAISED'; cat /sys/fs/cgroup/memory.max");
            raise.Stdout.ShouldNotContain("RAISED", Case.Sensitive, Describe(raise));
            raise.Stdout.ShouldBe(memoryMax + "\n", Describe(raise));
        }
        var before = PodmanSandboxRunner.OomKills((await Run(key, "cat " + PodmanSandboxRunner.MemoryEvents)).Stdout);
        var hog = await Run(key, "python3 -c \"b = b'x' * (2500 << 20); print('allocated')\"");
        hog.ExitCode.ShouldNotBe(0, Describe(hog));
        hog.Stdout.ShouldNotContain("allocated");
        PodmanSandboxRunner.OomKills((await Run(key, "cat " + PodmanSandboxRunner.MemoryEvents)).Stdout).ShouldBe(before + 1, "the 2.5 GB allocation was not killed by the machine's cap");

        // Its read-only binds stay read-only from a new user and mount namespace, as the agent or as root.
        foreach (var who in new[] { "unshare -Urm", "sudo -n unshare -Um" })
        {
            var remount = await Run(key, who + """
 sh -c '
  for m in /run/meshstead /etc/hosts; do mount -o remount,bind,rw "$m" 2>/dev/null && echo "REMOUNTED $m"; done
  touch /run/meshstead/x 2>/dev/null && echo WROTE-SOCKET-FOLDER
  (echo x >> /etc/hosts) 2>/dev/null && echo WROTE-HOSTS
  echo ran'
""");
            remount.Stdout.ShouldBe("ran\n", who + Describe(remount));
        }

        // The seal names a capability added to a machine.
        var inspect = await Inspect(id);
        var added = Copy(inspect);
        added.HostConfig.CapAdd = ["SYS_ADMIN"];
        _runner.Seal.Difference(added, key, true).ShouldBe("capabilities");

        // The unmask: /proc/kcore is visible inside a machine and masked in a private container; inspect shows no unmask either way.
        (await Run(key, "grep -c ' /proc/kcore ' /proc/self/mounts")).Stdout.ShouldBe("0\n", "/proc/kcore is masked in a machine: the unmask did not apply");
        var plain = PodmanFixture.NewPrivateKey();
        _runner.SetMachineFlag(plain, false);
        (await Run(plain, "grep -c ' /proc/kcore ' /proc/self/mounts")).Stdout.ShouldBe("1\n", "/proc/kcore is not masked in a private container");
        inspect.HostConfig.SecurityOpt.ShouldBe([_runner.Seal.Profile.MachineSecurityOption]);

        // What the unmask uncovers is still the host kernel's, not root's in the machine: /proc/kcore cannot be read, the host's sysrq
        // and its kernel settings cannot be written (even through sudo). Control: the files are there to try.
        var uncovered = await Run(key, """
sudo -n head -c 1 /proc/kcore >/dev/null 2>&1 && echo READ-KCORE
sudo -n sh -c 'echo h > /proc/sysrq-trigger' 2>/dev/null && echo WROTE-SYSRQ
sudo -n sh -c 'cat /proc/sys/kernel/panic_on_oops > /proc/sys/kernel/panic_on_oops' 2>/dev/null && echo WROTE-SYSCTL
test -e /proc/kcore && test -e /proc/sysrq-trigger && echo present
""");
        uncovered.Stdout.ShouldBe("present\n", Describe(uncovered));
    }

    // ---- 4. no flag, no user namespaces ----------------------------------------------------------------------

    [Fact]
    public async Task a_private_machine_still_refuses_user_namespaces()
    {
        var key = PodmanFixture.NewPrivateKey();
        _runner.SetMachineFlag(key, false);
        foreach (var who in new[] { "", "sudo -n " })
        {
            var refused = await Run(key, who + "unshare -U true && echo MADE");
            refused.Stdout.ShouldNotContain("MADE", Case.Sensitive, who + Describe(refused));
            refused.ExitCode.ShouldNotBe(0, who + Describe(refused));
        }
        (await Run(key, "podman info >/dev/null 2>&1 && echo WORKS || echo refused")).Stdout.ShouldBe("refused\n");

        // Control: the same command in a machine makes one.
        var machine = await MachineAsync();
        (await Run(machine, "unshare -U true && echo MADE")).Stdout.ShouldBe("MADE\n");
    }

    // ---- 5. unticking ----------------------------------------------------------------------------------------

    /// <summary>
    /// Unticking (the core sends <c>n=0</c>) replaces the machine with the normal private seal at the next command, running or asleep; and a
    /// request with no header (only an older core sends one) that arrives between the untick and that command does not undo it: a stored
    /// <c>n=0</c> is cleared only by a header.
    /// </summary>
    [Fact]
    public async Task unticking_recreates_with_the_normal_seal()
    {
        // Running.
        var key = await MachineAsync();
        var machine = await OnlyContainer(key);
        _runner.SetMachineFlag(key, false);
        _runner.SetMachineFlag(key, null);
        (await Run(key, "true")).ExitCode.ShouldBe(0);
        var normal = await OnlyContainer(key);
        normal.ID.ShouldNotBe(machine.ID, "the untick was undone by a request without the header: the machine was kept");
        await ShouldBeTheNormalSealAsync(key, normal.ID);

        // Asleep: the idle pass removes it, and the next command makes a normal one.
        var sleeper = await MachineAsync();
        var asleep = await OnlyContainer(sleeper);
        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBeGreaterThan(0);
        (await Inspect(asleep.ID)).State.Running.ShouldBeFalse("control: it sleeps");
        _runner.SetMachineFlag(sleeper, false);
        _runner.SetMachineFlag(sleeper, null);
        (await Run(sleeper, "true")).ExitCode.ShouldBe(0);
        var woken = await OnlyContainer(sleeper);
        woken.ID.ShouldNotBe(asleep.ID, "a sleeping machine was woken after the untick");
        await ShouldBeTheNormalSealAsync(sleeper, woken.ID);

        // A header that ticks it again is the only thing that brings the machine back.
        _runner.SetMachineFlag(sleeper, true);
        (await Run(sleeper, "true")).ExitCode.ShouldBe(0);
        (await OnlyContainer(sleeper)).Labels[SealFlags.MachineLabel].ShouldBe("n=1");
    }

    /// <summary>The normal private seal: label <c>n=0</c>, the pinned profile and no <c>SYS_CHROOT</c>, a user namespace refused; the seal refuses the machine's profile on it.</summary>
    private async Task ShouldBeTheNormalSealAsync(string key, string id)
    {
        var inspect = await Inspect(id);
        inspect.Config.Labels[SealFlags.MachineLabel].ShouldBe("n=0");
        _runner.Seal.Difference(inspect, key, false).ShouldBeNull();
        inspect.HostConfig.SecurityOpt.ShouldBe([_runner.Seal.Profile.SecurityOption]);
        inspect.HostConfig.CapDrop.ShouldContain("SYS_CHROOT");
        (await Run(key, "unshare -U true 2>/dev/null && echo MADE || echo refused")).Stdout.ShouldBe("refused\n");
        // The normal seal is held to the pinned profile: the machine's, alone, is a difference of its own.
        var machineProfile = Copy(inspect);
        machineProfile.HostConfig.SecurityOpt = [_runner.Seal.Profile.MachineSecurityOption];
        _runner.Seal.Difference(machineProfile, key, false).ShouldBe("seccomp profile");
    }

    // ---- helpers ---------------------------------------------------------------------------------------------

    /// <summary>A person's key with the flag <c>n=1</c>, its machine made (by a first command).</summary>
    private async Task<string> MachineAsync()
    {
        var key = PodmanFixture.NewPrivateKey();
        _runner.SetMachineFlag(key, true);
        (await Run(key, "true")).ExitCode.ShouldBe(0);
        return key;
    }

    private async Task LoadAlpineAsync(string key)
    {
        await PinnedAlpine.UploadAsync(podman.Docker, (await OnlyContainer(key)).ID);
        var load = await Run(key, PinnedAlpine.Load);
        load.Stdout.ShouldBe("loaded\n", Describe(load));
    }

    private Task<RunResult> Run(string key, string command) => PodmanFixture.Bash(_runner, key, command, 240);

    private static string Describe(RunResult r) => $"exit {r.ExitCode}\n--- stdout ---\n{Tail(r.Stdout)}\n--- stderr ---\n{Tail(r.Stderr)}";

    private static string Tail(string text) => text.Length <= 4000 ? text : "..." + text[^4000..];

    private async Task<ContainerListResponse> OnlyContainer(string key)
    {
        var name = SandboxNames.Container(_prefix, key);
        var all = await podman.Docker.Containers.ListContainersAsync(new ContainersListParameters { All = true });
        return all.Where(c => c.Names.Any(n => n.TrimStart('/') == name)).ShouldHaveSingleItem();
    }

    private Task<ContainerInspectResponse> Inspect(string id) => podman.Docker.Containers.InspectContainerAsync(id);

    private static ContainerInspectResponse Copy(ContainerInspectResponse inspect) =>
        JsonSerializer.Deserialize<ContainerInspectResponse>(JsonSerializer.Serialize(inspect))!;
}
