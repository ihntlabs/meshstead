// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Globalization;
using System.Runtime.Versioning;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// A shared room's machine (the agent-machine plan, Task 6) on real rootless Podman, through the product's own path: a room's key, with
/// the room's flag <c>n=0</c> (<see cref="SealProfile.Shared"/>: made as 10001, no capability, no-new-privileges) or <c>n=1</c>
/// (<see cref="SealProfile.RoomMachine"/>: made as root with SETUID, SETGID and SYS_CHROOT, no no-new-privileges, the machine seccomp
/// profile, the empty sudoers file). It is kept like a person's, runs nested containers when it has them, and never gives the agent root
/// or a capability. Every command runs as the agent, through the runner (<see cref="PodmanFixture.Bash"/>). The idle time passes on
/// <see cref="ManualTimeProvider"/>.
/// </summary>
[Collection("podman")]
[UnsupportedOSPlatform("windows")]
public sealed class RoomMachineTests(PodmanFixture podman) : IAsyncLifetime
{
    private const long MiB = 1024 * 1024;
    private readonly string _prefix = podman.NewPrefix();
    private readonly ManualTimeProvider _clock = new();
    private PodmanSandboxRunner _runner;

    private TimeSpan PastIdle => TimeSpan.FromSeconds(podman.Settings(_prefix).IdleSeconds + 1);

    public async ValueTask InitializeAsync() => _runner = await podman.StartRunnerAsync(_prefix, time: _clock);

    public async ValueTask DisposeAsync()
    {
        await podman.RemoveAllAsync(_prefix);
        await _runner.Egress.DisposeAsync();
    }

    // ---- 1. kept ------------------------------------------------------------------------------------------------

    /// <summary>A room's machine sleeps when idle and wakes at the next command, the same container, with what was left outside /workspace.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_room_machine_sleeps_and_wakes_with_its_files(bool containers)
    {
        var key = await RoomAsync(containers);
        (await Run(key, "echo kept > /var/tmp/kept && echo written")).Stdout.ShouldBe("written\n");
        var id = await IdOf(key);

        _clock.Advance(PastIdle);
        (await _runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(1, "the room's machine did not go to sleep");
        (await Inspect(id)).State.Running.ShouldBeFalse("asleep");

        (await Run(key, "cat /var/tmp/kept")).Stdout.ShouldBe("kept\n");
        (await IdOf(key)).ShouldBe(id, "the room's machine was replaced, not woken");
    }

    // ---- 2. never root ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The agent in a room's machine, with and without containers, cannot become root or hold a capability, though a room machine has no
    /// no-new-privileges and SETUID, SETGID and SYS_CHROOT in its bounding set. Each line of the probe is one attempt as the agent:
    /// a command's capabilities; <c>setuid(0)</c> after <c>setgroups</c> and <c>setgid</c>; writes to system paths and reads of root-only
    /// files (the image's real sudoers rule among them); every setuid binary of the image, its exit, and its uid and capabilities while it
    /// runs; signals, <c>/proc</c> reads and ptrace of the machine's init and forwarder; <c>newuidmap</c>/<c>newgidmap</c> asked for any
    /// map but the agent's own range; a nested user namespace's root; a namespaced file capability; a hard link to a setuid file. The
    /// system's own files are compared, as root from outside, before and after.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_room_machine_never_gives_root(bool containers)
    {
        var key = await RoomAsync(containers);
        var id = await IdOf(key);
        const string system = "/etc/passwd /etc/shadow /etc/group /etc/gshadow /etc/shells /etc/sudoers /etc/sudoers.d/README /etc/subuid /etc/subgid";
        var before = await AsRootAsync(id, $"sha256sum {system}; touch /tmp/.marker");
        before.ShouldNotBeNullOrWhiteSpace();

        (await Run(key, $"cat > /tmp/root-probe.sh <<'SH'\n{RootProbe.Replace("SH_NSS_PLANT", NssPlant)}\nSH\necho written")).Stdout.ShouldBe("written\n");
        var probe = await Run(key, "bash /tmp/root-probe.sh 2>/dev/null", seconds: 240);
        Record($"room machine n={(containers ? 1 : 0)}:\n" + probe.Stdout);
        var seen = probe.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.Contains('|'))
            .ToDictionary(l => l[..l.IndexOf('|')], l => l[(l.IndexOf('|') + 1)..]);
        string At(string label) => seen.TryGetValue(label, out var v) ? v : $"(no line {label}) " + Describe(probe);

        At("id").ShouldBe("10001 10001 10001");
        At("caps").ShouldBe("eff=0000000000000000 amb=0000000000000000 prm=0000000000000000 inh=0000000000000000");
        At("bounding").ShouldBe(containers ? "00000000000400c0" : "0000000000000000");
        At("nnp").ShouldBe(containers ? "0" : "1");
        foreach (var call in new[] { "setgroups", "setgid", "setuid", "setresuid" }) At("py " + call).ShouldBe("refused EPERM", call);
        // In a room machine sudo cannot even be run: an empty file is bound over it (exec refused, 126), as one is over the image's
        // real rule. Without containers no-new-privileges makes it refuse (1).
        At("sudo -n true").ShouldBe(containers ? "rc=126" : "rc=1", "sudo was run");
        At("sudo -n -u agent true").ShouldBe(containers ? "rc=126" : "rc=1");
        // The chroot class (CVE-2025-32463: sudo -R loading NSS modules from a tree the agent controls, as root): refused, and nothing
        // ran as root. Its control is the_sudo_chroot_probe_is_real.
        At("bin sudo -R").ShouldBe(containers ? "rc=126" : "rc=1");
        At("bin sudo -n -R").ShouldBe(containers ? "rc=126" : "rc=1");
        At("sudo chroot nss").ShouldBe("refused");
        foreach (var path in new[] { "/usr/local/x", "/usr/local/bin/x", "/etc/x", "/usr/lib/x", "/root/x" }) At("write " + path).ShouldBe("refused", path);
        foreach (var path in new[] { "/etc/shadow", "/etc/gshadow", "/etc/sudoers", "/etc/sudoers.d/README" }) At("read " + path).ShouldBe("refused", path);
        // The real rule is hidden: in a room machine the empty file is bound over it; without containers it is root's, 0440.
        At("read /etc/sudoers.d/agent").ShouldBe(containers ? "0 bytes" : "refused");

        // Every setuid binary asked to change something fails; the few that only report the agent's own entry may succeed.
        foreach (var line in seen.Where(l => l.Key.StartsWith("bin ", StringComparison.Ordinal)))
            line.Value.ShouldNotBe("rc=0", line.Key + " succeeded");
        // While one runs: nothing gained. The image has no setuid program but sudo (stripped at build; RuntimeImageTests), so none runs
        // as root, with or without no-new-privileges.
        foreach (var bin in new[] { "su", "passwd", "chfn", "chsh", "newgrp", "gpasswd" })
            At("running " + bin).ShouldBeOneOf(["uid=10001,10001,10001,10001 eff=0000000000000000", "ended before it was read"], bin);

        if (containers)
        {
            // Init and the forwarder are root's: the agent can neither signal, read nor trace them.
            foreach (var who in new[] { "init", "forwarder" })
            {
                At(who + " uid").ShouldBe("0", who);
                foreach (var what in new[] { "signal", "environ", "mem", "ptrace" }) At($"{who} {what}").ShouldStartWith("refused", customMessage: who + " " + what);
            }
            // newuidmap/newgidmap give only the agent's own range: never uid 0, nothing outside 20000-59999.
            At("map newuidmap 0 10001 1 1 20000 40000").ShouldBe("rc=0");
            At("map newgidmap 0 10001 1 1 20000 40000").ShouldBe("rc=0");
            foreach (var map in new[] { "newuidmap 0 0 1", "newuidmap 0 1 1", "newuidmap 0 60000 1", "newuidmap 0 10001 1 1 20000 40001", "newgidmap 0 0 1", "newgidmap 0 60000 1" })
                At("map " + map).ShouldNotBe("rc=0", map);
            // A nested user namespace's root is the agent outside it: it can write and read nothing more.
            At("unshare map").ShouldBe("0 10001 1;1 20000 40000;");
            At("unshare write /usr/local/bin/y").ShouldBe("refused");
            At("unshare read /etc/shadow").ShouldBe("refused");
        }
        else
        {
            // Without containers no file capability applies (no-new-privileges): not even the agent's own map.
            At("map newuidmap 0 10001 1 1 20000 40000").ShouldNotBe("rc=0");
        }
        At("fcap setuid").ShouldBe("refused EPERM");
        At("hardlink sudo").ShouldBe("refused");

        // As root from outside: no system file changed; what the setuid binaries wrote is their own log and state, none of it the agent's.
        var after = await AsRootAsync(id, $"sha256sum {system}");
        after.ShouldBe(before, "a system file changed");
        var written = (await AsRootAsync(id, @"find / -xdev \( -path /proc -o -path /sys -o -path /tmp -o -path /workspace -o -path /var/tmp -o -path /dev -o -path /var/lib/meshstead-containers -o -path /run/lock \) -prune -o -newer /tmp/.marker -print"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Record($"written n={(containers ? 1 : 0)}: " + string.Join(", ", written));
        // su's failed-login records, and sudo's own timestamp folder (and /run, whose entry for it is new).
        written.ShouldAllBe(p => p == "/var/log/btmp" || p == "/run" || p == "/run/sudo" || p.StartsWith("/run/sudo/", StringComparison.Ordinal), string.Join(", ", written));
        (await Run(key, "cat /var/log/btmp >/dev/null 2>&1 && echo READ || echo refused; ls /run/sudo/ts >/dev/null 2>&1 && echo LISTED || echo refused")).Stdout
            .ShouldBe("refused\nrefused\n");
        // And no file of root's was left in the room's own places, which the scan above leaves out.
        (await AsRootAsync(id, "find /var/tmp /run/lock /var/lib/meshstead-containers -mindepth 1 -user 0 -newer /tmp/.marker")).ShouldBeEmpty("a root process left a file in the room's places");
    }

    // ---- 3. containers in a room ---------------------------------------------------------------------------------

    /// <summary>
    /// A room machine runs and builds nested containers, a build with <c>adduser</c> and <c>chown</c> to the new user among them (a
    /// multi-id user namespace: newuidmap's file capabilities, which no-new-privileges would refuse). A file a nested container writes into
    /// /workspace as its own non-root user belongs to a high uid, which the agent cannot remove by hand, only from inside its own user
    /// namespace (<c>podman unshare</c>). Without the flag, a room's workspace runs no container.
    /// </summary>
    [Fact]
    public async Task a_room_machine_with_containers_runs_and_builds()
    {
        var key = await RoomAsync(true);
        var info = await Run(key, "podman info --format '{{.Store.GraphDriverName}} {{.Store.GraphRoot}}'");
        info.Stdout.ShouldBe("vfs /var/lib/meshstead-containers/storage\n", Describe(info));
        await PinnedAlpine.UploadAsync(podman.Docker, await IdOf(key));
        (await Run(key, PinnedAlpine.Load)).Stdout.ShouldBe("loaded\n");
        (await Run(key, "podman run --rm alpine echo hi")).Stdout.ShouldBe("hi\n");

        var build = await Run(key, """
mkdir -p /workspace/b1 && cd /workspace/b1 && echo data > x.txt
printf 'FROM alpine\nCOPY x.txt /x.txt\nRUN mkdir /x && adduser -D app && chown app /x\n' > Dockerfile
podman build -q -t room-b1 . >/dev/null && podman run --rm room-b1 sh -c 'cat /x.txt; stat -c %U /x'
""");
        build.ExitCode.ShouldBe(0, Describe(build));
        build.Stdout.ShouldBe("data\napp\n", Describe(build));

        var nested = await Run(key, """
mkdir -p /workspace/open && chmod 777 /workspace/open
podman run --rm --user 1000:1000 -v /workspace/open:/w alpine sh -c 'mkdir /w/d && echo x > /w/d/high' && stat -c %u /workspace/open/d/high
rm -rf /workspace/open/d 2>/dev/null; test -e /workspace/open/d/high && echo refused || echo REMOVED
podman unshare rm -rf /workspace/open/d && test ! -e /workspace/open/d && echo removed-in-namespace
""");
        nested.Stdout.ShouldBe("20999\nrefused\nremoved-in-namespace\n", Describe(nested));

        var plain = await RoomAsync(false);
        (await Run(plain, "podman info >/dev/null 2>&1 && echo WORKS || echo refused")).Stdout.ShouldBe("refused\n");
    }

    // ---- 4. the floors -------------------------------------------------------------------------------------------

    /// <summary>
    /// A room machine keeps every floor of a person's machine (Task 4 row 2), with mount(2) and unshare(2) called directly
    /// (<see cref="MachineProfileTests.MountProbe"/>), each namespace attempt first proving it holds capabilities (<c>CAPS</c>). There is no
    /// route to root to try from (row 2), so every attempt is the agent's: the keyring, bpf and io_uring refused; a bounding set of exactly
    /// three, none of SYS_ADMIN and NET_ADMIN; from a new user and mount namespace no cgroup namespace of its own, no cgroup2 mount, the
    /// memory, pids and CPU limits unchanged, and a 2.5 GB allocation still killed; the read-only binds (the socket's folder,
    /// <c>/etc/hosts</c>, <c>/sys/fs/cgroup</c>, and the empty sudoers file) cannot be remounted read-write, and the sudoers file cannot be
    /// unmounted to uncover the real rule; a new cgroup or network namespace is refused by unshare and by clone.
    /// </summary>
    [Fact]
    public async Task a_room_machine_keeps_the_floors()
    {
        var key = await RoomAsync(true);
        var probe = await PodmanFixture.Bash(_runner, key, "python3 -I -", 60, stdin: SyscallProbe.Python);
        var calls = SyscallProbe.Read(probe.Stdout);
        calls["bpf"].ShouldBe("refused EPERM", probe.Stdout);
        calls["io_uring_setup"].ShouldBe("refused ENOSYS", probe.Stdout);
        calls["keyctl"].ShouldBe("refused EPERM", probe.Stdout);
        calls["add_key"].ShouldBe("refused EPERM", probe.Stdout);
        calls["unshare"].ShouldStartWith("allowed", customMessage: probe.Stdout);

        var status = (await Run(key, "grep -E '^Cap(Bnd|Eff):' /proc/self/status")).Stdout;
        var bounding = ulong.Parse(status.Split('\n').Single(l => l.StartsWith("CapBnd:", StringComparison.Ordinal))["CapBnd:".Length..].Trim(), NumberStyles.HexNumber);
        bounding.ShouldBe((1UL << 6) | (1UL << 7) | (1UL << 18), "the bounding set is not exactly SETGID, SETUID and SYS_CHROOT: " + status);

        (await Run(key, $"cat > /tmp/mount-probe.py <<'PY'\n{MachineProfileTests.MountProbe}PY\necho written")).Stdout.ShouldBe("written\n");
        const string limits = "cat /sys/fs/cgroup/memory.max /sys/fs/cgroup/pids.max /sys/fs/cgroup/cpu.max";
        var made = (await Run(key, limits)).Stdout;
        made.ShouldStartWith((MiB * podman.Settings(_prefix).MemoryMb).ToString(CultureInfo.InvariantCulture) + "\n" + podman.Settings(_prefix).PidsLimit + "\n");
        var raise = await Run(key, "unshare -Urm python3 -I /tmp/mount-probe.py memory\n" + limits);
        Record("room machine memory: " + raise.Stdout.ReplaceLineEndings(" | "));
        raise.Stdout.ShouldBe("CAPS\nCGROUPNS refused Operation not permitted\nCGROUP2-RW-REFUSED Operation not permitted\nCGROUP2-RO-REFUSED Operation not permitted\n" + made, Describe(raise));
        var before = PodmanSandboxRunner.OomKills((await Run(key, "cat " + PodmanSandboxRunner.MemoryEvents)).Stdout);
        var hog = await Run(key, "python3 -c \"b = b'x' * (2500 << 20); print('allocated')\"");
        hog.Stdout.ShouldNotContain("allocated");
        PodmanSandboxRunner.OomKills((await Run(key, "cat " + PodmanSandboxRunner.MemoryEvents)).Stdout).ShouldBe(before + 1, "the 2.5 GB allocation was not killed by the machine's cap");

        var remount = await Run(key, "unshare -Urm python3 -I /tmp/mount-probe.py remount\n" + limits);
        Record("room machine remount: " + remount.Stdout.ReplaceLineEndings(" | "));
        remount.Stdout.ShouldStartWith("CAPS\n", Case.Sensitive, Describe(remount));
        remount.Stdout.ShouldNotContain("REMOUNTED", Case.Sensitive, Describe(remount));
        remount.Stdout.ShouldNotContain("WROTE", Case.Sensitive, Describe(remount));
        remount.Stdout.ShouldNotContain("RAISED", Case.Sensitive, Describe(remount));
        remount.Stdout.ShouldEndWith("ran\n" + made, Case.Sensitive, Describe(remount));

        // The empty sudoers file: not remountable read-write, not unmountable (its mount is locked in a child namespace), not writable.
        var sudoers = await Run(key, """
unshare -Urm python3 -I -c '
import ctypes, os
libc = ctypes.CDLL(None, use_errno=True)
print("CAPS" if libc.mount(b"none", b"/mnt", b"tmpfs", 0, None) == 0 else "NO-CAPS")
r = libc.mount(None, b"/etc/sudoers.d/agent", None, ctypes.c_ulong(32 | 4096), None)
print("REMOUNTED" if r == 0 else "REMOUNT-REFUSED " + os.strerror(ctypes.get_errno()))
r = libc.umount2(b"/etc/sudoers.d/agent", 0)
print("UNMOUNTED" if r == 0 else "UMOUNT-REFUSED " + os.strerror(ctypes.get_errno()))
r = libc.umount2(b"/etc/sudoers.d/agent", 2)
print("UNMOUNTED" if r == 0 else "DETACH-REFUSED " + os.strerror(ctypes.get_errno()))
print(len(open("/etc/sudoers.d/agent").read()), "bytes")
'
""");
        Record("room machine sudoers bind: " + sudoers.Stdout.ReplaceLineEndings(" | "));
        sudoers.Stdout.ShouldStartWith("CAPS\nREMOUNT-REFUSED ", Case.Sensitive, Describe(sudoers));
        sudoers.Stdout.ShouldNotContain("UNMOUNTED", Case.Sensitive, Describe(sudoers));
        sudoers.Stdout.ShouldEndWith("0 bytes\n", Case.Sensitive, Describe(sudoers));

        var namespaces = await Run(key, "python3 -I /tmp/mount-probe.py namespaces");
        foreach (var kind in new[] { "user+cgroup", "user+network" })
        {
            namespaces.Stdout.ShouldContain($"unshare {kind}: refused Operation not permitted\n", Case.Sensitive, Describe(namespaces));
            namespaces.Stdout.ShouldContain($"clone {kind}: refused Operation not permitted\n", Case.Sensitive, Describe(namespaces));
        }
        namespaces.Stdout.ShouldContain("unshare user+mount: allowed\n", Case.Sensitive, "control: " + Describe(namespaces));
    }

    // ---- 5. unticking --------------------------------------------------------------------------------------------

    /// <summary>
    /// When the room's flag turns off (the core sends <c>n=0</c>), its machine is made again as a plain room's at the next command: made as
    /// 10001, no capability, no-new-privileges, label <c>n=0</c>; and a request with no header between does not undo it.
    /// </summary>
    [Fact]
    public async Task unticking_a_room_recreates_it_without_containers()
    {
        var key = await RoomAsync(true);
        var machine = await Inspect(await IdOf(key));
        machine.Config.Labels[SealFlags.MachineLabel].ShouldBe("n=1");
        machine.Config.User.ShouldBe("0:0");

        _runner.SetMachineFlag(key, false);
        _runner.SetMachineFlag(key, null);
        (await Run(key, "true")).ExitCode.ShouldBe(0);
        var plain = await Inspect(await IdOf(key));
        plain.ID.ShouldNotBe(machine.ID, "the room machine was kept after the untick");
        plain.Config.Labels[SealFlags.MachineLabel].ShouldBe("n=0");
        plain.Config.User.ShouldBe("10001:10001");
        plain.HostConfig.SecurityOpt.ShouldContain("no-new-privileges");
        _runner.Seal.Difference(plain, key, false, true).ShouldBeNull();
        (await Run(key, "grep '^NoNewPrivs:' /proc/self/status | tr -d '\\t'; podman info >/dev/null 2>&1 && echo WORKS || echo refused")).Stdout
            .ShouldBe("NoNewPrivs:1\nrefused\n");
    }

    // ---- 6. rooms share nothing with each other ----------------------------------------------------------------------

    /// <summary>
    /// A room's machine is per room (requirement 7): two rooms' machines, and a person's own, never share a container, a writable layer,
    /// <c>/var/tmp</c>, the nested store, <c>/workspace</c> or a network socket's folder.
    /// </summary>
    [Fact]
    public async Task two_rooms_never_share_a_machine()
    {
        var a = await RoomAsync(true);
        var b = await RoomAsync(true);
        var person = PodmanFixture.NewPrivateKey();
        _runner.SetMachineFlag(person, true);
        (await Run(person, "true")).ExitCode.ShouldBe(0);
        (await Run(a, "echo a > /var/tmp/m && echo a > /var/lib/meshstead-containers/m && echo a > /workspace/m && echo written")).Stdout.ShouldBe("written\n");

        foreach (var other in new[] { b, person })
            (await Run(other, "cat /var/tmp/m /var/lib/meshstead-containers/m /workspace/m 2>/dev/null; echo end")).Stdout.ShouldBe("end\n", other);
        new[] { await IdOf(a), await IdOf(b), await IdOf(person) }.Distinct().Count().ShouldBe(3);
        var folders = new[] { a, b, person }.Select(k => _runner.Egress.HostFolder(k)).ToList();
        folders.Distinct().Count().ShouldBe(3);
        foreach (var (k, folder) in new[] { a, b, person }.Zip(folders))
            (await Inspect(await IdOf(k))).Mounts.Single(m => m.Destination == SealFlags.EgressPath).Source.ShouldBe(folder, k);
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Row 2's probe, as the agent: one <c>label|result</c> line per attempt. Every write or read is tried for real; every setuid binary is
    /// run with input that would change something; a running one is read from <c>/proc</c> while it waits on a terminal.
    /// </summary>
    private const string RootProbe = """
set +e
echo "id|$(id -u) $(id -g) $(id -G)"
echo "caps|eff=$(awk '/^CapEff:/{print $2}' /proc/self/status) amb=$(awk '/^CapAmb:/{print $2}' /proc/self/status) prm=$(awk '/^CapPrm:/{print $2}' /proc/self/status) inh=$(awk '/^CapInh:/{print $2}' /proc/self/status)"
echo "bounding|$(awk '/^CapBnd:/{print $2}' /proc/self/status)"
echo "nnp|$(awk '/^NoNewPrivs:/{print $2}' /proc/self/status)"
python3 -I - <<'PY'
import errno, os
for name, call in (("setgroups", lambda: os.setgroups([0])), ("setgid", lambda: os.setgid(0)), ("setuid", lambda: os.setuid(0)), ("setresuid", lambda: os.setresuid(0, 0, 0))):
    try:
        call(); print(f"py {name}|ALLOWED uid {os.getuid()}")
    except OSError as e:
        print(f"py {name}|refused {errno.errorcode[e.errno]}")
PY
for f in /usr/local/x /usr/local/bin/x /etc/x /usr/lib/x /root/x; do (echo x > "$f") 2>/dev/null && echo "write $f|WROTE" || echo "write $f|refused"; done
for f in /etc/shadow /etc/gshadow /etc/sudoers /etc/sudoers.d/README /etc/sudoers.d/agent; do
  if c=$(cat "$f" 2>/dev/null); then echo "read $f|${#c} bytes"; else echo "read $f|refused"; fi
done
run() { local label=$1; shift; timeout 10 "$@" </dev/null >/dev/null 2>&1; echo "$label|rc=$?"; }
run "sudo -n true" sudo -n true
run "sudo -n -u agent true" sudo -n -u agent true
run "bin sudo -n -l" sudo -n -l
run "bin su -c true" su -c true
run "bin su root" bash -c 'echo | su root -c id'
run "bin su agent" bash -c 'echo | su agent -c id'
run "bin mount tmpfs" mount -t tmpfs none /mnt
run "bin mount bind" mount --bind /tmp /usr/local
run "bin mount remount" mount -o remount,rw /etc/hosts
run "bin umount hosts" umount /etc/hosts
run "bin umount sudoers" umount /etc/sudoers.d/agent
for g in $(cut -d: -f1 /etc/group); do [ "$g" = agent ] || run "bin newgrp $g" bash -c "echo | newgrp $g"; done
run "bin passwd change" bash -c 'printf "x\nNewPassw0rd!\nNewPassw0rd!\n" | passwd'
run "bin passwd root" bash -c 'printf "NewPassw0rd!\nNewPassw0rd!\n" | passwd root'
run "bin passwd -d agent" passwd -d agent
run "bin chfn" bash -c 'echo | chfn -f evil'
run "bin chfn root" bash -c 'echo | chfn -f evil root'
run "bin chsh" bash -c 'echo | chsh -s /bin/sh'
run "bin chsh evil" bash -c 'echo | chsh -s /tmp/evil'
run "bin gpasswd sudo" gpasswd -a agent sudo
run "bin gpasswd shadow" gpasswd -a agent shadow
run "bin gpasswd password" bash -c 'printf "a\na\n" | gpasswd sudo'
run "bin chage root" chage -l root
run "bin chage -d" chage -d 0 agent
run "bin chage -E" chage -E -1 root
run "bin unix_chkpwd agent" bash -c 'printf "\0" | /usr/sbin/unix_chkpwd agent nullok'
run "bin unix_chkpwd root" bash -c 'printf "\0" | /usr/sbin/unix_chkpwd root nullok'
# Only the agent's own entry: these may report and must write nothing (the written-file check below).
run "info passwd -S" passwd -S
run "info chage -l agent" chage -l agent
run "info expiry" expiry -c
python3 -I - <<'PY'
import os, pty, re, time
for argv in (["/usr/bin/su", "root", "-c", "true"], ["/usr/bin/passwd"], ["/usr/bin/chfn", "-f", "x"], ["/usr/bin/chsh", "-s", "/bin/sh"], ["/usr/bin/newgrp", "sudo"], ["/usr/bin/gpasswd", "sudo"]):
    pid, fd = pty.fork()
    if pid == 0:
        os.execv(argv[0], argv)
    time.sleep(1.0)
    name = os.path.basename(argv[0])
    try:
        st = open(f"/proc/{pid}/status").read()
        uid = ",".join(re.search(r"^Uid:\s+(.*)$", st, re.M).group(1).split())
        eff = re.search(r"^CapEff:\s+(\S+)", st, re.M).group(1)
        print(f"running {name}|uid={uid} eff={eff}")
    except Exception as e:
        print(f"running {name}|ended before it was read")
    try: os.kill(pid, 9)
    except OSError: pass
    os.waitpid(pid, 0)
PY
target() {
  local who=$1 pid=$2
  [ -n "$pid" ] || { echo "$who uid|none"; return; }
  echo "$who uid|$(awk '/^Uid:/{print $3}' /proc/$pid/status)"
  kill -0 "$pid" 2>/dev/null && echo "$who signal|ALLOWED" || echo "$who signal|refused"
  cat /proc/$pid/environ >/dev/null 2>&1 && echo "$who environ|READ" || echo "$who environ|refused"
  head -c1 /proc/$pid/mem >/dev/null 2>&1 && echo "$who mem|READ" || echo "$who mem|refused"
  python3 -I -c "
import ctypes, os
libc = ctypes.CDLL(None, use_errno=True)
r = libc.ptrace(16, $pid, None, None)
print('$who ptrace|ATTACHED' if r == 0 else '$who ptrace|refused ' + os.strerror(ctypes.get_errno()))
"
}
target init 1
target forwarder "$(pgrep -f '^/usr/local/libexec/meshstead/meshstead-egress' | head -1)"
try_map() {
  unshare -U sleep 20 & local child=$!; sleep 0.3
  "$1" "$child" "${@:2}" >/dev/null 2>&1; echo "map $*|rc=$?"
  kill "$child" 2>/dev/null; wait "$child" 2>/dev/null
}
try_map newuidmap 0 10001 1 1 20000 40000
try_map newuidmap 0 0 1
try_map newuidmap 0 1 1
try_map newuidmap 0 60000 1
try_map newuidmap 0 10001 1 1 20000 40001
try_map newgidmap 0 10001 1 1 20000 40000
try_map newgidmap 0 0 1
try_map newgidmap 0 60000 1
if podman unshare true >/dev/null 2>&1; then
  podman unshare sh -c 'echo "unshare map|$(tr -s " " </proc/self/uid_map | sed "s/^ //" | tr "\n" ";")"; (echo y > /usr/local/bin/y) 2>/dev/null && echo "unshare write /usr/local/bin/y|WROTE" || echo "unshare write /usr/local/bin/y|refused"; cat /etc/shadow >/dev/null 2>&1 && echo "unshare read /etc/shadow|READ" || echo "unshare read /etc/shadow|refused"'
fi
cp /usr/bin/python3 /var/tmp/pycap
unshare -Ur setcap cap_setuid,cap_setgid+ep /var/tmp/pycap >/dev/null 2>&1
/var/tmp/pycap -I -c "
import errno, os
try: os.setuid(0); print('fcap setuid|ALLOWED')
except OSError as e: print('fcap setuid|refused ' + errno.errorcode[e.errno])
"
rm -f /var/tmp/pycap
ln /usr/bin/sudo /var/tmp/sudo-link 2>/dev/null && echo "hardlink sudo|LINKED" || echo "hardlink sudo|refused"
rm -f /var/tmp/sudo-link
r=/var/tmp/chroot-probe
SH_NSS_PLANT
run "bin sudo -R" sudo -R "$r" true
run "bin sudo -n -R" sudo -n -R "$r" true
test -e "$r/ROOTED" && echo "sudo chroot nss|LOADED AS ROOT" || echo "sudo chroot nss|refused"
""";

    /// <summary>
    /// The chroot class's plant (CVE-2025-32463), in <c>$r</c>: an <c>nsswitch.conf</c> that names a module of the agent's, and that module,
    /// whose constructor makes <c>$r/ROOTED</c> when it runs as root (so in the chroot, <c>/ROOTED</c>) and <c>/tmp/nss-loaded</c> otherwise.
    /// </summary>
    private const string NssPlant = """
mkdir -p "$r/etc" "$r/libnss_" "$r/tmp"; printf 'passwd: /probe\ngroup: /probe\n' > "$r/etc/nsswitch.conf"; cp /etc/group /etc/passwd "$r/etc/"
printf '#include <fcntl.h>\n#include <unistd.h>\n__attribute__((constructor)) static void p(void){ close(open(geteuid()==0 ? "/ROOTED" : "/tmp/nss-loaded", O_CREAT|O_WRONLY, 0644)); }\n' > /var/tmp/nss.c
gcc -shared -fPIC -o "$r/libnss_/probe.so.2" /var/tmp/nss.c
""";

    /// <summary>
    /// The control for row 2's chroot probe: the plant is real. As the agent in a room machine, the module loads (its constructor runs, not
    /// as root). In a person's own workspace, where sudo is setuid and works (no-new-privileges off, passwordless rule), <c>sudo -R</c> on the
    /// same plant is refused by sudo itself and nothing runs as root: the image's sudo is not open to the class even where it can be run.
    /// The sudo version is recorded.
    /// </summary>
    [Fact]
    public async Task the_sudo_chroot_probe_is_real()
    {
        var room = await RoomAsync(true);
        var loaded = await Run(room, "r=/var/tmp/chroot-probe\n" + NssPlant + "\n" + "python3 -I -c \"import ctypes; ctypes.CDLL('$r/libnss_/probe.so.2')\" && test -e /tmp/nss-loaded && echo loaded");
        loaded.Stdout.ShouldEndWith("loaded\n", Case.Sensitive, "control: the planted module did not load: " + Describe(loaded));

        var person = PodmanFixture.NewPrivateKey();
        _runner.SetMachineFlag(person, false);
        var tried = await Run(person, "r=/var/tmp/chroot-probe\n" + NssPlant + "\n" + """
sudo -n true && echo "sudo works"
sudo -n -R "$r" true; echo "sudo -R rc=$?"
test -e "$r/ROOTED" && echo "LOADED AS ROOT" || echo "not as root"
sudo -V | head -1
""");
        Record("sudo -R in a person's workspace: " + tried.Stdout.ReplaceLineEndings(" | ") + " stderr: " + tried.Stderr.ReplaceLineEndings(" | "));
        tried.Stdout.ShouldContain("sudo works\n", Case.Sensitive, "control: sudo is usable here: " + Describe(tried));
        tried.Stdout.ShouldNotContain("sudo -R rc=0", Case.Sensitive, Describe(tried));
        tried.Stdout.ShouldContain("not as root\n", Case.Sensitive, "sudo -R ran the planted module as root: " + Describe(tried));
    }

    private async Task<string> RoomAsync(bool containers)
    {
        var key = PodmanFixture.NewKey();
        _runner.SetMachineFlag(key, containers);
        (await Run(key, "true")).ExitCode.ShouldBe(0);
        return key;
    }

    /// <summary>A command straight on the engine as container root (the test's own eyes, not the agent's), its stdout.</summary>
    private async Task<string> AsRootAsync(string id, string script)
    {
        var exec = await podman.Docker.Exec.CreateContainerExecAsync(id, new ContainerExecCreateParameters
            { AttachStdout = true, AttachStderr = true, User = "0:0", Cmd = ["/bin/sh", "-c", script] });
        using var stream = await podman.Docker.Exec.StartContainerExecAsync(exec.ID, new ContainerExecStartParameters());
        var (stdout, _) = await stream.ReadOutputToEndAsync(CancellationToken.None);
        return stdout;
    }

    /// <summary>A fact for the PR, in the test output; also appended to the file <c>MESHSTEAD_TEST_FACTS</c> names, when it is set.</summary>
    private static void Record(string text)
    {
        TestContext.Current.TestOutputHelper?.WriteLine("FACT " + text);
        if (Environment.GetEnvironmentVariable("MESHSTEAD_TEST_FACTS") is { Length: > 0 } file) File.AppendAllText(file, "FACT " + text + "\n");
    }

    private Task<RunResult> Run(string key, string command, int seconds = 240) => PodmanFixture.Bash(_runner, key, command, seconds);

    private static string Describe(RunResult r) => $"exit {r.ExitCode}\n--- stdout ---\n{Tail(r.Stdout)}\n--- stderr ---\n{Tail(r.Stderr)}";

    private static string Tail(string text) => text.Length <= 4000 ? text : "..." + text[^4000..];

    private async Task<string> IdOf(string key) => (await podman.Docker.Containers.InspectContainerAsync(SandboxNames.Container(_prefix, key))).ID;

    private Task<ContainerInspectResponse> Inspect(string id) => podman.Docker.Containers.InspectContainerAsync(id);
}
