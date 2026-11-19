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
    /// <summary>
    /// Row 2's namespace attempts, with mount(2) and unshare(2) called directly (ctypes), so none can fail for a tool's reason (util-linux's
    /// mount uses the new mount API first, which the machine profile refuses). <c>direct</c>: as root in the machine, remount
    /// <c>/sys/fs/cgroup</c> read-write and write its limits. <c>memory</c>, in a new user and mount namespace: a tmpfs (<c>CAPS</c>, the
    /// control), a cgroup namespace of its own, then cgroup2 read-write and read-only, each written where it mounts. <c>remount</c>: a tmpfs
    /// (<c>CAPS</c>), then each read-only bind remounted read-write, and written. <c>namespaces</c>: each namespace kind asked for in a child
    /// process, by unshare and by clone. Every step prints its result or its errno.
    /// </summary>
    internal const string MountProbe = """
import ctypes, os, sys
libc = ctypes.CDLL(None, use_errno=True)
MS_RDONLY, MS_REMOUNT, MS_BIND = 1, 32, 4096
NEWNS, NEWCGROUP, NEWUSER, NEWNET, SIGCHLD = 0x20000, 0x02000000, 0x10000000, 0x40000000, 17
LIMITS = ("memory.max", "pids.max", "cpu.max")
CGROUP = "/sys/fs/cgroup"
def err():
    return os.strerror(ctypes.get_errno())
def mount(src, target, fstype, flags):
    r = libc.mount(src and src.encode(), target.encode(), fstype and fstype.encode(), ctypes.c_ulong(flags), None)
    return None if r == 0 else err()
def write(path, text):
    try:
        with open(path, "w") as f: f.write(text)
        return None
    except OSError as e:
        return e.strerror
def caps():
    error = mount("none", "/mnt", "tmpfs", 0)
    print("CAPS" if error is None else "NO-CAPS " + error)
    libc.umount2(b"/mnt", 0)
def raise_limits(folder, what):
    for limit in LIMITS:
        error = write(folder + "/" + limit, "max")
        print(f"RAISED {limit}" if error is None else f"{what}-WRITE-REFUSED {limit} {error}")
def in_child(call):
    pid = os.fork()
    if pid == 0:
        ctypes.set_errno(0)
        r = call()
        os.write(1, (("allowed" if r >= 0 else "refused " + err()) + "\n").encode())
        os._exit(0)
    os.waitpid(pid, 0)
def clone_child(number, flags):
    r = libc.syscall(number, flags | SIGCHLD, 0, 0, 0, 0)
    if r == 0: os._exit(0)
    return r
mode = sys.argv[1]
if mode == "direct":
    print("REMOUNT-CGROUP " + (mount(None, "/sys/fs/cgroup", None, MS_REMOUNT) or "ok"))
    raise_limits("/sys/fs/cgroup", "DIRECT")
elif mode == "memory":
    caps()
    print("CGROUPNS " + ("made" if libc.unshare(NEWCGROUP) == 0 else "refused " + err()))
    for name, flags in (("RW", 0), ("RO", MS_RDONLY)):
        error = mount("none", "/mnt", "cgroup2", flags)
        if error is not None:
            print(f"CGROUP2-{name}-REFUSED {error}")
            continue
        raise_limits("/mnt", "CGROUP2-" + name)
        libc.umount2(b"/mnt", 0)
elif mode == "remount":
    caps()
    for target in ("/run/meshstead", "/etc/hosts", CGROUP):
        error = mount(None, target, None, MS_REMOUNT | MS_BIND)
        print("REMOUNTED " + target if error is None else f"REMOUNT-REFUSED {target} {error}")
    # The machine's cgroup files bound elsewhere, and that bind remounted read-write: a bind keeps the read-only lock.
    error = mount(CGROUP, "/mnt", None, MS_BIND)
    print("BOUND /mnt" if error is None else "BIND-REFUSED /mnt " + error)
    if error is None:
        error = mount(None, "/mnt", None, MS_REMOUNT | MS_BIND)
        print("REMOUNTED /mnt" if error is None else "REMOUNT-REFUSED /mnt " + error)
    for folder in (CGROUP, "/mnt"):
        error = write(folder + "/memory.max", "max")
        print(f"RAISED {folder}" if error is None else f"WRITE-REFUSED {folder} {error}")
    libc.umount2(b"/mnt", 0)
    if write("/run/meshstead/x", "x") is None: print("WROTE /run/meshstead/x")
    try:
        with open("/etc/hosts", "a") as f: f.write("x")
        print("WROTE /etc/hosts")
    except OSError:
        pass
    print("ran")
elif mode == "namespaces":
    clone = {"x86_64": 56, "aarch64": 220}[os.uname().machine]
    for name, flags in (("user+mount", NEWUSER | NEWNS), ("user+cgroup", NEWUSER | NEWCGROUP), ("user+network", NEWUSER | NEWNET),
                        ("cgroup", NEWCGROUP), ("network", NEWNET)):
        print(f"unshare {name}: ", end="", flush=True)
        in_child(lambda: libc.unshare(flags))
        print(f"clone {name}: ", end="", flush=True)
        in_child(lambda: clone_child(clone, flags))

""";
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
        _runner.Seal.Difference(await Inspect(container.ID), key, true, true).ShouldBeNull();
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

        // The namespace attempts below call mount(2) themselves (MountProbe): util-linux's mount uses the new mount API first, which the
        // machine profile refuses with EPERM, so it fails before the kernel's own rules are ever asked. Each attempt first shows the
        // namespace holds capabilities (CAPS: a tmpfs mounts there), so a refusal after it is the kernel's, not a missing capability.
        await WriteProbeAsync(key);


        // It cannot raise its own memory, process or CPU limit (agent-machine plan, Task 4 fix round: with a cgroup namespace of its own,
        // root keeping its capabilities in a nested user namespace mounted cgroup2 read-write and raised memory.max, the host's cgroup2
        // having no nsdelegate). Directly, root (through sudo) is refused: /sys/fs/cgroup is read-only (EROFS), and remounting it needs
        // SYS_ADMIN over the machine (EPERM). From a new user and mount namespace, the agent and root keeping its capabilities (--keep-caps:
        // unmapped root would hold none) hold every capability there (CAPS); a cgroup namespace of their own is refused (the machine
        // profile), and so a cgroup2 mount (it needs SYS_ADMIN over the cgroup namespace's owner, the machine's user namespace). Nothing is
        // RAISED, and every limit is the one it was made with.
        const string limits = "cat /sys/fs/cgroup/memory.max /sys/fs/cgroup/pids.max /sys/fs/cgroup/cpu.max";
        var made = (await Run(key, limits)).Stdout;
        made.ShouldStartWith((MiB * podman.Settings(_prefix).MemoryMb).ToString(CultureInfo.InvariantCulture) + "\n" + podman.Settings(_prefix).PidsLimit + "\n");
        var direct = await Run(key, "sudo -n python3 -I /tmp/mount-probe.py direct\n" + limits);
        Record("direct: " + direct.Stdout.ReplaceLineEndings(" | "));
        direct.Stdout.ShouldBe("REMOUNT-CGROUP Operation not permitted\n"
            + string.Concat(new[] { "memory.max", "pids.max", "cpu.max" }.Select(l => $"DIRECT-WRITE-REFUSED {l} Read-only file system\n")) + made, Describe(direct));
        foreach (var who in new[] { "unshare -Urm", "sudo -n unshare -Um --keep-caps" })
        {
            var raise = await Run(key, who + " python3 -I /tmp/mount-probe.py memory\n" + limits);
            Record($"{who}: " + raise.Stdout.ReplaceLineEndings(" | "));
            raise.Stdout.ShouldBe("CAPS\nCGROUPNS refused Operation not permitted\nCGROUP2-RW-REFUSED Operation not permitted\nCGROUP2-RO-REFUSED Operation not permitted\n" + made,
                who + ": " + Describe(raise));
        }
        var before = PodmanSandboxRunner.OomKills((await Run(key, "cat " + PodmanSandboxRunner.MemoryEvents)).Stdout);
        var hog = await Run(key, "python3 -c \"b = b'x' * (2500 << 20); print('allocated')\"");
        hog.ExitCode.ShouldNotBe(0, Describe(hog));
        hog.Stdout.ShouldNotContain("allocated");
        PodmanSandboxRunner.OomKills((await Run(key, "cat " + PodmanSandboxRunner.MemoryEvents)).Stdout).ShouldBe(before + 1, "the 2.5 GB allocation was not killed by the machine's cap");

        // Its read-only binds stay read-only from a new user and mount namespace, as the agent or as root keeping its capabilities: each
        // holds capabilities there (CAPS), and neither can remount the binds read-write (mount(2) MS_REMOUNT|MS_BIND) or write through them.
        // /sys/fs/cgroup too: remounted in place, and bound onto /mnt and that bind remounted read-write (the kernel keeps the read-only
        // lock on a bind made in a less privileged mount namespace); its memory.max is written through both, and no limit moves.
        foreach (var who in new[] { "unshare -Urm", "sudo -n unshare -Um --keep-caps" })
        {
            var remount = await Run(key, who + " python3 -I /tmp/mount-probe.py remount\n" + limits);
            Record($"{who}: " + remount.Stdout.ReplaceLineEndings(" | "));
            remount.Stdout.ShouldStartWith("CAPS\n", Case.Sensitive, who + ": the namespace held no capability: " + Describe(remount));
            remount.Stdout.ShouldNotContain("REMOUNTED", Case.Sensitive, who + ": " + Describe(remount));
            remount.Stdout.ShouldNotContain("WROTE", Case.Sensitive, who + ": " + Describe(remount));
            remount.Stdout.ShouldNotContain("RAISED", Case.Sensitive, who + ": " + Describe(remount));
            remount.Stdout.ShouldContain("\nREMOUNT-REFUSED /sys/fs/cgroup ", Case.Sensitive, who + ": " + Describe(remount));
            remount.Stdout.ShouldContain("\nWRITE-REFUSED /sys/fs/cgroup ", Case.Sensitive, who + ": " + Describe(remount));
            remount.Stdout.ShouldContain("\nWRITE-REFUSED /mnt ", Case.Sensitive, who + ": the cgroup files' bind was never written through: " + Describe(remount));
            remount.Stdout.ShouldEndWith("ran\n" + made, Case.Sensitive, who + ": " + Describe(remount));
        }

        // The seal names a capability added to a machine.
        var inspect = await Inspect(id);
        var added = Copy(inspect);
        added.HostConfig.CapAdd = ["SYS_ADMIN"];
        _runner.Seal.Difference(added, key, true, true).ShouldBe("capabilities");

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

    /// <summary>
    /// A machine makes user namespaces (with mount namespaces), but not a cgroup or a network namespace of its own, by unshare or clone, as
    /// the agent or as root through sudo: the machine profile refuses them (EPERM), so nested containers share the machine's cgroup and
    /// network namespaces, the agent cannot raise its own limits (row 2) and has no network stack of its own (no CAP_NET_ADMIN over one,
    /// so no nf_tables).
    /// </summary>
    [Fact]
    public async Task a_machine_refuses_a_new_cgroup_or_network_namespace()
    {
        var key = await MachineAsync();
        await WriteProbeAsync(key);
        // The proof is user+cgroup and user+network (allowed by the kernel, refused by the profile: n01 and n02 are red on them). The bare
        // cgroup and network cases are extra checks only: without a new user namespace they need SYS_ADMIN over the machine, which neither
        // the agent nor root has, so the kernel refuses them with or without the profile's rules.
        var expected = string.Concat(new[] { "user+mount", "user+cgroup", "user+network", "cgroup", "network" }.Select(kind =>
        {
            var answer = kind == "user+mount" ? "allowed" : "refused Operation not permitted";
            return $"unshare {kind}: {answer}\nclone {kind}: {answer}\n";
        }));
        foreach (var who in new[] { "", "sudo -n " })
        {
            var asked = await Run(key, who + "python3 -I /tmp/mount-probe.py namespaces");
            Record($"namespaces {who}: " + asked.Stdout.ReplaceLineEndings(" | "));
            asked.Stdout.ShouldBe(expected, who + Describe(asked));
        }
        // The same through util-linux, as an agent would type it: --cgroup and --net fail, a user and mount namespace (the control) works.
        var typed = await Run(key, """
unshare -UrC true 2>/dev/null && echo MADE-CGROUP
unshare -Urn true 2>/dev/null && echo MADE-NETWORK
sudo -n unshare -UC --keep-caps true 2>/dev/null && echo ROOT-MADE-CGROUP
sudo -n unshare -Un --keep-caps true 2>/dev/null && echo ROOT-MADE-NETWORK
unshare -Urm true && echo control
""");
        typed.Stdout.ShouldBe("control\n", Describe(typed));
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
        _runner.Seal.Difference(inspect, key, false, true).ShouldBeNull();
        inspect.HostConfig.SecurityOpt.ShouldBe([_runner.Seal.Profile.SecurityOption]);
        inspect.HostConfig.CapDrop.ShouldContain("SYS_CHROOT");
        (await Run(key, "unshare -U true 2>/dev/null && echo MADE || echo refused")).Stdout.ShouldBe("refused\n");
        // The normal seal is held to the pinned profile: the machine's, alone, is a difference of its own.
        var machineProfile = Copy(inspect);
        machineProfile.HostConfig.SecurityOpt = [_runner.Seal.Profile.MachineSecurityOption];
        _runner.Seal.Difference(machineProfile, key, false, true).ShouldBe("seccomp profile");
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

    private async Task WriteProbeAsync(string key) =>
        (await Run(key, $"cat > /tmp/mount-probe.py <<'PY'\n{MountProbe}PY\necho written")).Stdout.ShouldBe("written\n");

    private async Task LoadAlpineAsync(string key)
    {
        await PinnedAlpine.UploadAsync(podman.Docker, (await OnlyContainer(key)).ID);
        var load = await Run(key, PinnedAlpine.Load);
        load.Stdout.ShouldBe("loaded\n", Describe(load));
    }

    /// <summary>A fact for the PR, in the test output; also appended to the file <c>MESHSTEAD_TEST_FACTS</c> names, when it is set.</summary>
    private static void Record(string text)
    {
        TestContext.Current.TestOutputHelper?.WriteLine("FACT " + text);
        if (Environment.GetEnvironmentVariable("MESHSTEAD_TEST_FACTS") is { Length: > 0 } file) File.AppendAllText(file, "FACT " + text + "\n");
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
