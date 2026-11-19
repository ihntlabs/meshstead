using System.Globalization;
using System.Text;
using Meshstead.Sandbox.MicroVm;
using Meshstead.TestSupport;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// The guest kit on a real KVM host (plan T1, rows 1-9): the root image as built, then machines booted the product's way, each
/// running a script as root through <c>meshstead.test=1</c>. Every number a row measures goes to the test output and to
/// <c>facts.log</c> beside the kits. Without KVM every row skips with the doctor's sentence (fails under MESHSTEAD_REQUIRE_KVM=1).
/// </summary>
[Collection("kvm")]
public sealed class BootHarnessTests(KvmFixture kvm, ITestOutputHelper output)
{
    private void Fact(string text)
    {
        output.WriteLine(text);
        kvm.Record(text);
    }

    // ------------------------------------------------------------------------------------------------- 1. the root image

    /// <summary>
    /// The root image keeps what the runtime image is: owners (root's system paths, the agent's container store), setuid only on
    /// sudo, and newuidmap's and newgidmap's file capabilities as v2 capabilities, which a guest's own kernel honours. Read with
    /// debugfs from the image file (host-made, never booted for this): every entry, walked by inode.
    /// </summary>
    [Fact]
    public async Task the_root_image_keeps_owners_modes_and_file_capabilities()
    {
        kvm.RequireOrSkip();
        var image = MachineFolders.RootImage(kvm.VmDirectory);
        var entries = await WalkAsync(image);
        Fact($"row1 root image: {entries.Count} entries, {new FileInfo(image).Length >> 20} MiB apparent");
        entries.Count.ShouldBeGreaterThan(10000, "the walk must have seen the whole image");

        Entry Get(string path) => entries.SingleOrDefault(e => e.Path == path) ?? throw new ShouldAssertException($"{path} is not in the image");
        var sudo = Get("/usr/bin/sudo");
        (sudo.Mode, sudo.Uid, sudo.Gid).ShouldBe((Convert.ToInt32("104755", 8), 0, 0));
        var store = Get("/var/lib/meshstead-containers");
        (store.Uid, store.Gid).ShouldBe((10001, 10001));
        var bin = Get("/usr/local/bin");
        (bin.Mode, bin.Uid, bin.Gid).ShouldBe((Convert.ToInt32("040755", 8), 0, 0));
        var init = Get("/usr/local/libexec/meshstead/guest-init");
        (init.Mode, init.Uid, init.Gid).ShouldBe((Convert.ToInt32("100755", 8), 0, 0));

        // Setuid or setgid regular files: exactly sudo.
        entries.Where(e => (e.Mode & Convert.ToInt32("170000", 8)) == Convert.ToInt32("100000", 8) && (e.Mode & Convert.ToInt32("6000", 8)) != 0)
            .Select(e => e.Path).ShouldBe(["/usr/bin/sudo"]);

        // magic 0x02000001 (v2, effective), permitted CAP_SETUID (bit 7) / CAP_SETGID (bit 6), nothing else, no root id.
        (await CapabilityAsync(image, "/usr/bin/newuidmap")).ShouldBe("0100000280000000000000000000000000000000");
        (await CapabilityAsync(image, "/usr/bin/newgidmap")).ShouldBe("0100000240000000000000000000000000000000");

        // And as a guest sees its root: the file capabilities of every file are exactly those two.
        await using var vm = await TestMachine.CreateAsync(kvm, memoryMb: 1024);
        var output = await vm.RunAsync("""
            /usr/bin/find / -xdev -type f -exec /usr/sbin/getcap {} + 2>/dev/null | LC_ALL=C /usr/bin/sort | /usr/bin/sed 's/^/cap /'
            """);
        output.Split('\n').Where(l => l.StartsWith("cap ", StringComparison.Ordinal))
            .ShouldBe(["cap /usr/bin/newgidmap cap_setgid=ep", "cap /usr/bin/newuidmap cap_setuid=ep"], output);
    }

    // ------------------------------------------------------------------------------------------------- 2. boot, lo and clock

    /// <summary>
    /// A cold boot (a fresh layer and workspace) reaches the script in under a second, from the unit's start to the guest's first
    /// line over vsock; lo is up; the guest's wall clock is within 2 s of the host's (the guest sends its clock, the host compares
    /// at arrival). Three boots; the median is held to the bound, every time is recorded.
    /// </summary>
    [Fact]
    public async Task a_guest_boots_with_lo_and_the_clock()
    {
        kvm.RequireOrSkip();
        var boots = new List<double>();
        for (var i = 0; i < 3; i++)
        {
            await using var vm = await TestMachine.CreateAsync(kvm);
            var channel = vm.Listen(TestMachine.SayPort, _ => Task.FromResult("ok"));
            var output = await vm.RunAsync("""
                say "READY $(date +%s%N)"
                read -r flags < /sys/class/net/lo/flags
                echo "lo $flags"
                for s in io_uring_disabled unprivileged_bpf_disabled dmesg_restrict perf_event_paranoid; do echo "sysctl $s=$(</proc/sys/kernel/$s)"; done
                echo "workspace $(cat /run/meshstead/workspace)"
                """);
            var ready = await channel.WaitForAsync("READY ", TimeSpan.FromSeconds(1));
            var guestNs = Parse.Long(ready.Text["READY ".Length..]);
            var skewMs = guestNs / 1e6 - ready.At.ToUnixTimeMilliseconds();
            var bootMs = ready.SinceStart.TotalMilliseconds;
            boots.Add(bootMs);
            Fact($"row2 boot {i + 1}: unit start to the script's first line {bootMs:0} ms; guest clock minus host clock {skewMs:0.0} ms; total to power-off {vm.Clock.ElapsedMilliseconds} ms");

            output.ShouldContain("meshstead-test-exit 0", Case.Sensitive, output);
            var flags = Convert.ToInt32(Parse.After(output, "lo"), 16);
            (flags & 1).ShouldBe(1, $"lo is not up (flags {Parse.After(output, "lo")})");
            Parse.After(output, "workspace").ShouldBe("ok");
            output.Split('\n').Where(l => l.StartsWith("sysctl ", StringComparison.Ordinal)).ShouldBe(
                ["sysctl io_uring_disabled=2", "sysctl unprivileged_bpf_disabled=1", "sysctl dmesg_restrict=1", "sysctl perf_event_paranoid=3"], output);
            Math.Abs(skewMs).ShouldBeLessThan(2000);
        }
        boots.Order().ElementAt(1).ShouldBeLessThan(1000, $"boots: {string.Join(", ", boots.Select(b => b.ToString("0", CultureInfo.InvariantCulture)))} ms");
    }

    // ------------------------------------------------------------------------------------------------- 3. node and python

    /// <summary>Node and Python start in the guest as the agent: first from the cold disk, then again; the times are recorded.</summary>
    [Fact]
    public async Task node_and_python_start_in_the_guest()
    {
        kvm.RequireOrSkip();
        await using var vm = await TestMachine.CreateAsync(kvm);
        var output = await vm.RunAsync("""
            as_agent() { "$RO"/usr/bin/setpriv --reuid=10001 --regid=10001 --init-groups -- /usr/bin/env HOME=/workspace "$@"; }
            t() { local s rc; s=$(date +%s%N); as_agent "$@" > /dev/null 2>&1; rc=$?; echo "$rc $(( ($(date +%s%N) - s) / 1000000 ))"; }
            echo "node-cold $(t /usr/local/bin/node -e 0)"
            echo "node-warm $(t /usr/local/bin/node -e 0)"
            echo "python-cold $(t /usr/bin/python3 -c pass)"
            echo "python-warm $(t /usr/bin/python3 -c pass)"
            """);
        output.ShouldContain("meshstead-test-exit 0", Case.Sensitive, output);
        foreach (var run in new[] { "node-cold", "node-warm", "python-cold", "python-warm" })
        {
            var parts = Parse.After(output, run).Split(' ');
            parts[0].ShouldBe("0", $"{run} failed:\n{output}");
            Fact($"row3 {run}: {parts[1]} ms");
        }
    }

    // ------------------------------------------------------------------------------------------------- 4. two guests

    /// <summary>
    /// Two machines run at once: each says it is up and waits until the host has heard from both, then reads the marker in its own
    /// workspace.
    /// </summary>
    [Fact]
    public async Task two_guests_run_at_once()
    {
        kvm.RequireOrSkip();
        var both = new TaskCompletionSource();
        var up = 0;
        async Task<string> Gate(string line)
        {
            if (Interlocked.Increment(ref up) == 2) both.TrySetResult();
            var done = await Task.WhenAny(both.Task, Task.Delay(TimeSpan.FromSeconds(30)));
            return done == both.Task ? "go" : "alone";
        }
        await using var a = await TestMachine.CreateAsync(kvm, memoryMb: 1024, workspaceFiles: new Dictionary<string, string> { ["marker"] = "marker-a" });
        await using var b = await TestMachine.CreateAsync(kvm, memoryMb: 1024, workspaceFiles: new Dictionary<string, string> { ["marker"] = "marker-b" });
        a.Listen(TestMachine.SayPort, Gate);
        b.Listen(TestMachine.SayPort, Gate);
        const string script = """
            echo "gate $(say UP)"
            echo "marker $(cat /workspace/marker)"
            """;
        await Task.WhenAll(a.StartAsync(script), b.StartAsync(script));
        var outputs = await Task.WhenAll(a.WaitAsync(TimeSpan.FromSeconds(90)), b.WaitAsync(TimeSpan.FromSeconds(90)));
        Parse.After(outputs[0], "gate").ShouldBe("go", outputs[0]);
        Parse.After(outputs[1], "gate").ShouldBe("go", outputs[1]);
        Parse.After(outputs[0], "marker").ShouldBe("marker-a");
        Parse.After(outputs[1], "marker").ShouldBe("marker-b");
        Fact("row4 two guests at once: each read its own workspace marker");
    }

    // ------------------------------------------------------------------------------------------------- 5. MemoryMax

    /// <summary>
    /// A guest that touches all of its RAM (a root hog outside the commands' cgroup, which the guest's own OOM killer ends) never
    /// takes the VMM past its unit's MemoryMax: the unit is alive when the hog is gone, its memory.peak is at most memory.max
    /// (the guest's RAM plus 256 MiB, pinned), and the host's OOM killer never ran in it.
    /// <para>
    /// D3-ONLY, TO BE DELETED IN T6: it measures the transient unit's MemoryMax, which option B (the VMM a direct child of the
    /// service, no systemd) does not have. Under option B the container's own memory limit bounds the sum of the VMs.
    /// </para>
    /// <para>
    /// Measured (2026-11-19): the peak is about 990 MiB for a 1024 MiB guest, because the guest's OOM killer acts before every
    /// guest page is touched. So the VMM does not need the 256 MiB under this load, and a MemoryMax without it also held; what
    /// catches a dropped overhead is the pinned memory.max (and VmmArgvTests.the_unit_properties_are_pinned).
    /// </para>
    /// </summary>
    [Fact]
    public async Task memory_max_holds_when_the_guest_touches_all_ram()
    {
        kvm.RequireOrSkip();
        await using var vm = await TestMachine.CreateAsync(kvm, memoryMb: 1024);
        string? host = null;
        vm.Listen(TestMachine.SayPort, async line =>
        {
            if (line != "HOG_DONE") return "ok";
            var cg = await vm.CgroupAsync();
            var max = Parse.Long(File.ReadAllText(Path.Combine(cg, "memory.max")));
            var peak = Parse.Long(File.ReadAllText(Path.Combine(cg, "memory.peak")));
            var oom = File.ReadLines(Path.Combine(cg, "memory.events")).Single(l => l.StartsWith("oom_kill ", StringComparison.Ordinal))[9..];
            host = $"max={max} peak={peak} oom_kill={oom}";
            return "ok";
        });
        var output = await vm.RunAsync("""
            say HOG_START
            ( echo 1000 > /proc/self/oom_score_adj
              exec /usr/bin/python3 -c 'chunks = []
            while True: chunks.append(b"\x01" * (32 << 20))' ) > /dev/null 2>&1
            echo "hog-exit $?"
            echo "guest-oom $(dmesg | grep -c 'Out of memory: Killed process')"
            echo "host $(say HOG_DONE)"
            """, limit: TimeSpan.FromSeconds(180));
        Fact($"row5 MemoryMax: hog-exit {Parse.After(output, "hog-exit")}, guest OOM kills {Parse.After(output, "guest-oom")}; host at HOG_DONE: {host ?? "(never asked: the guest did not get there)"}");
        host.ShouldNotBeNull($"the guest never reported its hog done (the VMM died?):\n{output}");
        Parse.After(output, "hog-exit").ShouldBe("137");
        var values = host.Split(' ').ToDictionary(p => p.Split('=')[0], p => Parse.Long(p.Split('=')[1]));
        // Pinned, not computed from the constant: the unit's limit is the guest's 1024 MiB plus the 256 MiB overhead.
        values["max"].ShouldBe(1280L << 20);
        // The precondition: the guest really touched (nearly) all of its RAM, so the VMM's peak is close to the guest's size.
        values["peak"].ShouldBeGreaterThan(900L << 20, "the hog did not touch the guest's RAM, so the row proves nothing");
        values["peak"].ShouldBeLessThanOrEqualTo(values["max"]);
        values["oom_kill"].ShouldBe(0);
        output.ShouldContain("meshstead-test-exit 0", Case.Sensitive, output);
    }

    // ------------------------------------------------------------------------------------------------- 6. nested Podman

    /// <summary>
    /// Rootless Podman as the agent in the stock guest kernel, with file-capability newuidmap (no-new-privileges off): a run and a
    /// two-step build of the pinned alpine, loaded from the test disk (the guest has no network). A failure here stops the plan:
    /// it goes to the owner (our own kernel is a release burden, not an automatic task).
    /// </summary>
    [Fact]
    public async Task nested_podman_runs_in_the_stock_kernel()
    {
        kvm.RequireOrSkip();
        var alpine = await AlpineTarAsync();
        await using var vm = await TestMachine.CreateAsync(kvm, workspaceGb: 4);
        var output = await vm.RunAsync($$"""
            /usr/bin/install -d -o 10001 -g 10001 -m 0700 /run/user/10001
            /usr/bin/install -o 10001 -g 10001 -m 0644 alpine.tar /workspace/alpine.tar
            /usr/bin/install -d -o 10001 -g 10001 /workspace/b
            printf 'FROM docker.io/library/alpine:latest\nRUN echo two-step > /a\nRUN cat /a\n' > /workspace/b/Containerfile
            cat > /workspace/nested.sh <<'AGENT'
            {{PinnedAlpine.Load}} && podman run --rm docker.io/library/alpine:latest echo nested-hi \
              && podman build -t localhost/t1-two-step /workspace/b && echo build-ok
            AGENT
            echo "caps $(/usr/sbin/getcap /usr/bin/newuidmap)"
            cd /workspace
            "$RO"/usr/bin/setpriv --reuid=10001 --regid=10001 --init-groups -- /usr/bin/env -i HOME=/workspace XDG_RUNTIME_DIR=/run/user/10001 \
              PATH=/usr/local/bin:/usr/bin:/bin /bin/bash /workspace/nested.sh 2>&1
            echo "podman-exit $?"
            """, new Dictionary<string, byte[]> { ["alpine.tar"] = alpine }, TimeSpan.FromSeconds(180));
        Fact($"row6 nested podman: podman-exit {Parse.After(output, "podman-exit")}");
        output.ShouldContain("caps /usr/bin/newuidmap cap_setuid=ep", Case.Sensitive, output);
        output.ShouldContain("loaded", Case.Sensitive, output);
        output.ShouldContain("nested-hi", Case.Sensitive, output);
        output.ShouldContain("two-step", Case.Sensitive, output);
        output.ShouldContain("build-ok", Case.Sensitive, output);
        Parse.After(output, "podman-exit").ShouldBe("0", output);
    }

    // ------------------------------------------------------------------------------------------------- guest-busy

    /// <summary>
    /// guest-busy counts what the commands left running in the cgroup work, but not rootless Podman's pause process: after a
    /// nested run as the agent (in work) it prints 0 though the pause process is still there, and 1 once a sleep is left running.
    /// </summary>
    [Fact]
    public async Task guest_busy_does_not_count_the_podman_pause_process()
    {
        kvm.RequireOrSkip();
        var alpine = await AlpineTarAsync();
        await using var vm = await TestMachine.CreateAsync(kvm, workspaceGb: 4);
        var output = await vm.RunAsync($$"""
            /usr/bin/install -d -o 10001 -g 10001 -m 0700 /run/user/10001
            /usr/bin/install -o 10001 -g 10001 -m 0644 alpine.tar /workspace/alpine.tar
            cat > /workspace/run.sh <<'AGENT'
            {{PinnedAlpine.Load}} && podman run --rm docker.io/library/alpine:latest true && echo nested-ran
            AGENT
            as_agent_in_work() { ( echo $BASHPID > /sys/fs/cgroup/work/cgroup.procs && cd /workspace && exec "$RO"/usr/bin/setpriv --reuid=10001 --regid=10001 --init-groups -- \
              /usr/bin/env -i HOME=/workspace XDG_RUNTIME_DIR=/run/user/10001 PATH=/usr/local/bin:/usr/bin:/bin "$@" ); }
            as_agent_in_work /bin/bash /workspace/run.sh 2>&1 | tail -2
            # conmon ends a moment after the run: wait (at most 10 s) for the count to settle.
            for i in $(seq 1 50); do n=$(/run/meshstead/ro/usr/local/libexec/meshstead/guest-busy); [ "$n" = 0 ] && break; sleep 0.2; done
            for p in $(cat $(find /sys/fs/cgroup/work -name cgroup.procs)); do echo "work-process $(tr '\0' ' ' < /proc/$p/cmdline)"; done
            echo "busy-after-podman $n"
            as_agent_in_work /bin/sleep 300 &
            sleep 0.5
            echo "busy-with-a-sleep $(/run/meshstead/ro/usr/local/libexec/meshstead/guest-busy)"
            """, new Dictionary<string, byte[]> { ["alpine.tar"] = alpine }, TimeSpan.FromSeconds(180));
        Fact("guest-busy: " + string.Join(" | ", output.Split('\n').Where(l => l.StartsWith("work-process", StringComparison.Ordinal) || l.StartsWith("busy-", StringComparison.Ordinal))));
        output.ShouldContain("nested-ran", Case.Sensitive, output);
        // The precondition: the pause process is really there, in work.
        output.Split('\n').ShouldContain("work-process podman ", output);
        Parse.After(output, "busy-after-podman").ShouldBe("0", output);
        Parse.After(output, "busy-with-a-sleep").ShouldBe("1", output);
    }

    // ------------------------------------------------------------------------------------------------- 7. idle CPU

    /// <summary>An idle guest (bash init, no agent yet) uses under 1 % of one core over 60 s, read from its unit's cpu.stat.</summary>
    [Fact]
    public async Task idle_cpu_is_near_zero()
    {
        kvm.RequireOrSkip();
        await using var vm = await TestMachine.CreateAsync(kvm);
        var channel = vm.Listen(TestMachine.SayPort, _ => Task.FromResult("ok"));
        await vm.StartAsync("""
            say IDLE
            sleep 100
            """);
        await channel.WaitForAsync("IDLE", TimeSpan.FromSeconds(10));
        await Task.Delay(2000); // let the boot settle
        var cg = await vm.CgroupAsync();
        long Usage() => Parse.Long(File.ReadLines(Path.Combine(cg, "cpu.stat")).Single(l => l.StartsWith("usage_usec ", StringComparison.Ordinal))[11..]);
        var u0 = Usage();
        var t0 = System.Diagnostics.Stopwatch.StartNew();
        await Task.Delay(TimeSpan.FromSeconds(60));
        var u1 = Usage();
        var percent = (u1 - u0) / (t0.Elapsed.TotalMilliseconds * 1000) * 100;
        await kvm.Units.StopAsync(vm.Unit, CancellationToken.None);
        Fact($"row7 idle CPU over {t0.Elapsed.TotalSeconds:0.0} s: {(u1 - u0) / 1000} ms of CPU = {percent:0.000} % of one core");
        percent.ShouldBeLessThan(1.0);
    }

    // ------------------------------------------------------------------------------------------------- 8. landlock and egress

    /// <summary>
    /// Under --landlock, the guest's AF_VSOCK connect to (2, 3128) reaches a socket another process made at sock/v_3128 (the
    /// egress listener's place) and round-trips. Precondition: the host kernel has landlock (an LSM of this kernel).
    /// <para>
    /// What it shows: the connect works under landlock. What it does NOT show: confinement. cloud-hypervisor v54 adds the vsock
    /// socket's folder to its own landlock rules (vm_config.rs, <c>impl ApplyLandlock for VsockConfig</c>), and its landlock ABI (V3)
    /// does not restrict connect(2) on a path socket, so no argv can make landlock refuse this connect. That --landlock is on at all
    /// is checked here and pinned by <see cref="VmmArgvTests.the_vmm_argv_is_pinned"/>.
    /// </para>
    /// </summary>
    [Fact]
    public async Task landlock_allows_a_guest_connect_to_a_socket_another_process_made()
    {
        kvm.RequireOrSkip();
        File.ReadAllText("/sys/kernel/security/lsm").Split(',').ShouldContain("landlock", "this kernel has no landlock, so the row proves nothing");
        await using var vm = await TestMachine.CreateAsync(kvm);
        VmmArgv.For(vm.Spec, kvm.Paths).ShouldContain("--landlock");
        vm.Listen(vm.Folders.EgressSocket, line => Task.FromResult(line == "ping" ? "pong" : "what?"));
        var output = await vm.RunAsync("""
            echo "egress-reply $(printf 'ping\n' | "$RO"/usr/bin/socat -t 10 - VSOCK-CONNECT:2:3128,shut-none)"
            """);
        Parse.After(output, "egress-reply").ShouldBe("pong", output);
        Fact("row8 landlock: the guest's vsock connect to (2, 3128) round-tripped through sock/v_3128 under --landlock");
    }

    // ------------------------------------------------------------------------------------------------- 9. a full host disk

    /// <summary>
    /// The machine's disks/ sits on a 256 MB fuse2fs file system, filled to a few MB: the guest's write to /workspace fails (what it
    /// sees is recorded). After space returns, the guest boots again and its own e2fsck -n of the workspace is clean. A recorded
    /// behaviour (it sets the free-space floor); without fuse2fs the row skips with a sentence.
    /// </summary>
    [Fact]
    public async Task a_full_host_disk_is_an_error_in_the_guest_and_clean_after()
    {
        kvm.RequireOrSkip();
        const string Fuse2fs = "/usr/bin/fuse2fs";
        const string Fusermount = "/usr/bin/fusermount3";
        if (!File.Exists(Fuse2fs) || !File.Exists(Fusermount))
            Assert.Skip("fuse2fs is not installed on this host, so a full host disk cannot be made without root (install fuse2fs to run this row).");

        await using var vm = await TestMachine.CreateAsync(kvm, memoryMb: 1024, makeDisks: false);
        var backing = Path.Combine(vm.Folders.Root, "fuse.img");
        await using (var f = new FileStream(backing, FileMode.CreateNew)) f.SetLength(256L << 20);
        var uid = (await Run.Async("/usr/bin/id", ["-u"], TimeSpan.FromSeconds(5))).Stdout.Trim();
        (await Run.Async(MachineFolders.MkfsExt4, ["-q", "-F", "-m", "0", "-E", $"root_owner={uid}:{uid}", backing], TimeSpan.FromSeconds(30))).ShouldSucceed("mkfs of the small disk");
        (await Run.Async(Fuse2fs, [backing, vm.Folders.Disks, "-o", "rw"], TimeSpan.FromSeconds(30))).ShouldSucceed("fuse2fs");
        try
        {
            // The workspace and the layer as the product makes them (sparse). The layer is allocated in full first, so the guest's own
            // start (the overlay's folders) does not need host space; the test disk is written in full by the harness.
            await MachineFolders.CreateSparseExt4(vm.Folders.WorkspaceImage, 1, ownerUid: 10001);
            await using (var layer = new FileStream(vm.Folders.LayerImage, FileMode.CreateNew)) layer.Write(new byte[64 << 20]);
            (await Run.Async(MachineFolders.MkfsExt4, ["-q", "-F", "-m", "0", "-E", "nodiscard", vm.Folders.LayerImage], TimeSpan.FromSeconds(30))).ShouldSucceed("mkfs of the layer");

            // First boot's script first (the test disk takes host space), then fill the small disk to 4 MiB free.
            const string writer = """
                /usr/bin/dd if=/dev/urandom of=/workspace/big bs=1M count=64 conv=fsync status=none 2>&1
                echo "dd-exit $?"
                /usr/bin/sync -f /workspace/big 2>&1; echo "sync-exit $?"
                echo "touch $(touch /workspace/after 2>&1; echo $?)"
                echo "mount $(grep ' /workspace ' /proc/mounts)"
                dmesg | grep -E 'vdb|EXT4|I/O error|blk_update' | tail -12 | sed 's/^/dmesg /'
                """;
            vm.Listen(TestMachine.SayPort, _ => Task.FromResult("ok"));
            var free = new DriveInfo(vm.Folders.Disks).AvailableFreeSpace;
            Fact($"row9 small disk before the filler: {free >> 20} MiB free");
            var filler = Path.Combine(vm.Folders.Disks, "filler");
            await using (var fill = new FileStream(filler, FileMode.CreateNew))
            {
                var chunk = new byte[1 << 20];
                Array.Fill(chunk, (byte)1);
                // Leave room for the test disk (written by StartAsync) and 4 MiB.
                var target = free - (24L << 20);
                for (long n = 0; n + chunk.Length <= target; n += chunk.Length) fill.Write(chunk);
            }
            Fact($"row9 small disk with the filler: {new DriveInfo(vm.Folders.Disks).AvailableFreeSpace >> 20} MiB free before the test disk");
            var first = await vm.RunAsync(writer, limit: TimeSpan.FromSeconds(120));
            Fact($"row9 full disk: {new DriveInfo(vm.Folders.Disks).AvailableFreeSpace >> 20} MiB free after the boot; the guest saw: "
                 + string.Join(" | ", first.Split('\n').Where(l => l.Length > 0)));

            // Space returns: the guest boots again and checks its own workspace.
            File.Delete(filler);
            var second = await vm.RunAsync("""
                /usr/bin/umount /workspace 2>&1
                /usr/sbin/e2fsck -fn /dev/vdb 2>&1 | tail -8 | sed 's/^/fsck /'
                echo "fsck-exit ${PIPESTATUS[0]}"
                """, limit: TimeSpan.FromSeconds(120));
            Fact("row9 after space returned: " + string.Join(" | ", second.Split('\n').Where(l => l.Length > 0)));

            (Parse.After(first, "dd-exit") != "0" || Parse.After(first, "sync-exit") != "0" || Parse.After(first, "touch") != "0")
                .ShouldBeTrue($"the guest's write did not fail on a full host disk:\n{first}");
            Parse.After(second, "fsck-exit").ShouldBe("0", second);
        }
        finally
        {
            var state = await kvm.Units.StateAsync(vm.Unit, CancellationToken.None);
            if (state.IsRunning) await kvm.Units.KillAsync(vm.Unit, CancellationToken.None);
            await Task.Delay(500);
            await Run.Async(Fusermount, ["-u", vm.Folders.Disks], TimeSpan.FromSeconds(30));
        }
    }

    // ------------------------------------------------------------------------------------------------- helpers

    private sealed record Entry(string Path, int Mode, int Uid, int Gid);

    /// <summary>Every entry of an ext4 image, walked level by level with debugfs (<c>ls -p &lt;inode&gt;</c>).</summary>
    private static async Task<List<Entry>> WalkAsync(string image)
    {
        var all = new List<Entry>();
        var level = new List<(long Inode, string Path)> { (2, "") };
        var commands = Path.Combine(Path.GetTempPath(), "mstest-walk-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            while (level.Count > 0)
            {
                await File.WriteAllLinesAsync(commands, level.Select(d => $"ls -p <{d.Inode}>"));
                var run = await Run.Async(KvmFixture.Debugfs, ["-f", commands, image], TimeSpan.FromMinutes(2));
                run.ShouldSucceed("debugfs walk");
                var byInode = level.ToDictionary(d => d.Inode, d => d.Path);
                var next = new List<(long, string)>();
                string? current = null;
                foreach (var line in run.Stdout.Split('\n'))
                {
                    if (line.StartsWith("debugfs: ls -p <", StringComparison.Ordinal))
                    {
                        current = byInode[long.Parse(line["debugfs: ls -p <".Length..^1], CultureInfo.InvariantCulture)];
                        continue;
                    }
                    if (current is null || !line.StartsWith('/')) continue;
                    var p = line.Split('/');
                    if (p.Length < 8) continue;
                    var name = string.Join('/', p[5..^2]);
                    if (name is "." or "..") continue;
                    var entry = new Entry(current + "/" + name, Convert.ToInt32(p[2], 8), int.Parse(p[3], CultureInfo.InvariantCulture), int.Parse(p[4], CultureInfo.InvariantCulture));
                    all.Add(entry);
                    if ((entry.Mode & Convert.ToInt32("170000", 8)) == Convert.ToInt32("040000", 8)) next.Add((long.Parse(p[1], CultureInfo.InvariantCulture), entry.Path));
                }
                level = next;
            }
        }
        finally
        {
            File.Delete(commands);
        }
        return all;
    }

    private static async Task<string> CapabilityAsync(string image, string path)
    {
        var run = await Run.Async(KvmFixture.Debugfs, ["-R", $"ea_get -x {path} security.capability", image], TimeSpan.FromSeconds(30));
        var text = run.Stdout.Split('\n').FirstOrDefault(l => l.Contains('=')) ?? "";
        return text[(text.IndexOf('=') + 1)..].Replace(" ", "", StringComparison.Ordinal).Trim();
    }

    private async Task<byte[]> AlpineTarAsync()
    {
        var tar = Path.Combine(kvm.VmDirectory, "..", "alpine.tar");
        if (!File.Exists(tar))
        {
            if ((await Run.Async(KvmFixture.Podman, ["image", "exists", PinnedAlpine.Image], TimeSpan.FromSeconds(30))).Exit != 0)
                (await Run.Async(KvmFixture.Podman, ["pull", "-q", PinnedAlpine.Image], TimeSpan.FromMinutes(5))).ShouldSucceed("podman pull alpine");
            (await Run.Async(KvmFixture.Podman, ["save", "-q", "-o", tar + ".partial", PinnedAlpine.Image], TimeSpan.FromMinutes(2))).ShouldSucceed("podman save alpine");
            File.Move(tar + ".partial", tar, overwrite: true);
        }
        return await File.ReadAllBytesAsync(tar);
    }
}
