using System.Diagnostics;
using System.Text.Json.Nodes;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.MicroVm;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// The microVM backend on real microVMs (the plan's T6 rows 1-10 and 19), through the host's own pieces as the service makes them
/// (<see cref="VmRig.KvmAsync"/>: the runner, the workspace machines, the egress sockets) and the product's launcher: every VMM is a
/// child of this test process, as it is of the service. Each row has a prefix of its own. Run as the KVM test account
/// (<c>remote-test-vm.sh</c>); without KVM each row skips with the doctor's sentence, or fails under <c>MESHSTEAD_REQUIRE_KVM=1</c>.
/// </summary>
[Collection("kvm")]
public sealed class VmLifecycleTests(KvmFixture kvm)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(120);

    /// <summary>Row 1: a command's machine has its own kernel, and its workspace is its own disk.</summary>
    [Fact]
    public async Task a_command_runs_in_its_own_kernel()
    {
        kvm.RequireOrSkip();
        await using var rig = await VmRig.KvmAsync(kvm);
        var key = VmRig.NewKey(MachineKind.Person);

        var result = await rig.RunAsync(key,
            "cat /proc/sys/kernel/osrelease; while read -r dev mp rest; do [ \"$mp\" = /workspace ] && echo \"$dev\"; done < /proc/mounts; true");

        result.ExitCode.ShouldBe(0, result.Stderr);
        var lines = result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Length.ShouldBe(2, result.Stdout);
        lines[0].ShouldNotBe(File.ReadAllText("/proc/sys/kernel/osrelease").Trim(), "the command ran in the host's kernel");
        lines[1].ShouldBe("/dev/vdb", "the workspace is not the machine's own disk");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// A shared room's machine gives its commands root, as a person's does, unless the installation turns it off: then the room gets a new
    /// machine with none, and nothing root left in the old one's system is there, also not a line in its passwd.
    /// </summary>
    [Fact]
    public async Task a_room_has_root_unless_it_is_turned_off()
    {
        kvm.RequireOrSkip();
        var prefix = VmRig.NewPrefix();
        var key = VmRig.NewKey(MachineKind.Room);
        const string PipFolders = "for d in /usr/local/bin $(python3 -c 'import sysconfig; print(sysconfig.get_path(\"purelib\"))'); do [ -w $d ] && echo writable; done";
        await using (var on = await VmRig.KvmAsync(kvm, prefix: prefix, cleanUp: false))
        {
            var rooted = await on.RunAsync(key, $"""
                sudo -n id -u
                echo "venv ${"{PIP_REQUIRE_VIRTUALENV:-not required}"}"
                {PipFolders}
                """);
            rooted.Stdout.ShouldBe("0\nvenv not required\nwritable\nwritable\n", rooted.Stderr);

            // A command past its timeout that leaves a root process that ignores TERM: the group killer is root's, so it goes, and the machine stays up. (A
            // command that is itself the sudo is out of the timeout's reach: the machine is stopped, in a person's too.)
            var vmm = on.Launcher.Spawns[^1].Vmm;
            var stuck = await on.RunAsync(key, "sudo sh -c 'trap \"\" TERM; sleep 111' > /dev/null 2>&1 & wait", seconds: 3);
            stuck.End.ShouldBe(RunEnd.TimedOut);
            (await on.RunAsync(key, "pgrep -xc sleep; true")).Stdout.ShouldBe("0\n", "a root process outlived its command");
            on.Launcher.Spawns[^1].Vmm.ShouldBeSameAs(vmm);

            // A reset: a new system, and a file written the moment before (with no sync) kept.
            (await on.RunAsync(key, "sudo touch /usr/local/bin/old; echo recent > /workspace/recent")).ExitCode.ShouldBe(0);
            await on.Runner.StopAsync(key, Ct);
            (await on.RunAsync(key, "cat /workspace/recent; ls /usr/local/bin/old 2>/dev/null || echo new system")).Stdout.ShouldBe("recent\nnew system\n");

            (await on.RunAsync(key, """
                echo kept > /workspace/kept
                sudo sh -c 'cp /usr/bin/id /usr/local/bin/rootid && chmod 4755 /usr/local/bin/rootid && echo "10001:x:0:0::/:/bin/sh" >> /etc/passwd'
                sync
                """)).ExitCode.ShouldBe(0);
        }

        await using var off = await VmRig.KvmAsync(kvm, prefix: prefix, change: s => s.RoomRoot = false);
        await off.StartPassAsync();
        var room = await off.RunAsync(key, $"""
            sudo -n id -u 2>/dev/null || echo no sudo
            id -u
            cat /workspace/kept
            [ -e /usr/local/bin/rootid ] || echo new system
            echo "venv $PIP_REQUIRE_VIRTUALENV"
            {PipFolders}
            grep -E '^(NoNewPrivs|CapEff):' /proc/self/status
            awk '$5 == "/" {"{ print $6 }"}' /proc/self/mountinfo
            echo x >> /etc/passwd 2>/dev/null || echo passwd kept
            """);
        room.Stdout.ShouldStartWith("no sudo\n10001\nkept\nnew system\nvenv 1\nCapEff:\t0000000000000000\nNoNewPrivs:\t1\n", customMessage: room.Stderr);
        room.Stdout.ShouldContain("nosuid,nodev");
        room.Stdout.ShouldContain("passwd kept");
    }

    /// <summary>
    /// T12: a room's machine runs containers only with room root. Rootless Podman needs newuidmap's file capability, which the
    /// nosuid root of a room without root turns off: `podman info` (it makes the user namespace) works with room root and fails without.
    /// </summary>
    [Fact]
    public async Task a_room_has_containers_only_with_room_root()
    {
        kvm.RequireOrSkip();
        var key = VmRig.NewKey(MachineKind.Room);
        const string probe = "podman info --format '{{.Store.GraphDriverName}}' > /tmp/i.out 2>&1; echo \"info $?\"; tail -n 2 /tmp/i.out";

        await using (var on = await VmRig.KvmAsync(kvm))
        {
            var with = await on.RunAsync(key, probe);
            Parse.After(with.Stdout, "info").ShouldBe("0", with.Stdout);
            with.Stdout.ShouldContain("overlay", Case.Sensitive, with.Stdout);
        }

        await using var off = await VmRig.KvmAsync(kvm, change: s => s.RoomRoot = false);
        var without = await off.RunAsync(VmRig.NewKey(MachineKind.Room), probe);
        Parse.After(without.Stdout, "info").ShouldNotBe("0", without.Stdout);
        without.Stdout.ShouldContain("newuidmap", Case.Insensitive, without.Stdout);
    }

    /// <summary>Row 2: a package installed with sudo and a workspace file survive a sleep, and the machine is the same one (its record's time).</summary>
    [Fact]
    public async Task a_sleeping_machine_keeps_its_files_and_installs()
    {
        kvm.RequireOrSkip();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.IdleSeconds = 0);
        var key = VmRig.NewKey(MachineKind.Person);
        var install = await rig.RunAsync(key, """
            set -e
            mkdir -p pkg/DEBIAN pkg/usr/local/share/t6
            printf 'Package: t6-marker\nVersion: 1\nArchitecture: all\nMaintainer: t <t@example.invalid>\nDescription: t\n' > pkg/DEBIAN/control
            echo installed > pkg/usr/local/share/t6/marker
            dpkg-deb --build pkg t6.deb > /dev/null
            sudo dpkg -i t6.deb > /dev/null
            echo a > /workspace/a
            """);
        install.ExitCode.ShouldBe(0, install.Stderr);
        var created = MachineRecord.Read(rig.Folders(key))!.Created;

        (await rig.Machines.ReapIdleAsync(Ct)).ShouldBe(1, "control: the machine did not go to sleep");
        (await rig.Backend.LookAsync(key, Ct))!.State.ShouldBe(MachineState.Stopped);

        var after = await rig.RunAsync(key, "cat /usr/local/share/t6/marker /workspace/a; dpkg-query -W -f '${Status}\\n' t6-marker");
        after.ExitCode.ShouldBe(0, after.Stderr);
        after.Stdout.ShouldBe("installed\na\ninstall ok installed\n", "the install or the workspace file did not survive the sleep");
        MachineRecord.Read(rig.Folders(key))!.Created.ShouldBe(created, "the machine was made again, not woken");
        rig.Launcher.Spawns.Count.ShouldBe(2);
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>Row 3: a new root image replaces a sleeping machine (its layer); a second host's start pass then keeps the workspace and its undo points.</summary>
    [Fact]
    public async Task an_image_upgrade_then_a_restart_keeps_the_workspace_and_its_undo_points()
    {
        kvm.RequireOrSkip();
        // A VM folder of this row's own (the shared files hard-linked from the kit's), so its new root image is no other row's.
        var own = Path.Combine(Path.GetDirectoryName(kvm.VmDirectory)!, "t6-" + Guid.NewGuid().ToString("N")[..8]);
        var vm = Path.Combine(own, "vm");
        try
        {
            LinkShared(kvm.VmDirectory, vm);
            var prefix = VmRig.NewPrefix();
            var key = VmRig.NewKey(MachineKind.Person);
            MachineFolders folders;
            await using (var first = await VmRig.KvmAsync(kvm, prefix: prefix, vmDirectory: vm, change: s => s.IdleSeconds = 0, cleanUp: false))
            {
                (await first.RunAsync(key, "echo kept > /workspace/f")).ExitCode.ShouldBe(0);
                folders = first.Folders(key);
                Directory.CreateDirectory(folders.Checkpoints);
                await File.WriteAllTextAsync(Path.Combine(folders.Checkpoints, "undo-planted.img"), "an undo point");
                (await first.Machines.ReapIdleAsync(Ct)).ShouldBe(1, "control: the machine did not go to sleep");

                // The new root image: its record names another image id.
                var json = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(MachineFolders.Shared(vm), "root.json")))!;
                json["imageId"] = new string('3', 64);
                File.Delete(Path.Combine(MachineFolders.Shared(vm), "root.json"));
                await File.WriteAllTextAsync(Path.Combine(MachineFolders.Shared(vm), "root.json"), json.ToJsonString());
                (await first.Machines.ReapIdleAsync(Ct)).ShouldBe(1, "the sleeping machine of the old image was not replaced");
                File.Exists(folders.LayerImage).ShouldBeFalse("control: the old machine's layer is gone");
            }
            await using var second = await VmRig.KvmAsync(kvm, prefix: prefix, vmDirectory: vm);
            await second.StartPassAsync();

            File.Exists(folders.WorkspaceImage).ShouldBeTrue("the workspace went with its machine");
            File.ReadAllText(Path.Combine(folders.Checkpoints, "undo-planted.img")).ShouldBe("an undo point", "an undo point went with its machine");
            File.ReadAllText(folders.KeyFile).ShouldBe(key);
            var result = await second.RunAsync(key, "cat /workspace/f");
            result.Stdout.ShouldBe("kept\n", "the workspace was not the one the machine had");
            MachineRecord.Read(folders)!.ImageId.ShouldBe(new string('3', 64), "the new machine is not of the new image");
            second.Audit().ShouldBeEmpty();
        }
        finally
        {
            if (Directory.Exists(own)) Directory.Delete(own, recursive: true);
        }
    }

    /// <summary>Row 4: two commands into a sleeping machine boot it once.</summary>
    [Fact]
    public async Task two_commands_into_a_sleeping_machine_boot_it_once()
    {
        kvm.RequireOrSkip();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.IdleSeconds = 0);
        var key = VmRig.NewKey(MachineKind.Person);
        (await rig.RunAsync(key, "true")).ExitCode.ShouldBe(0);
        (await rig.Machines.ReapIdleAsync(Ct)).ShouldBe(1);

        var both = await Task.WhenAll(rig.RunAsync(key, "echo one"), rig.RunAsync(key, "echo two"));

        both.Select(r => (r.ExitCode, r.Stdout)).ShouldBe([(0, "one\n"), (0, "two\n")]);
        rig.Launcher.Spawns.Count.ShouldBe(2, "the sleeping machine was booted more than once for two commands");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// Row 5: a machine whose layer keeps its guest from coming up (a <c>/mnt</c> that is a symlink, which guest-init refuses before
    /// anything mounts on it) has its VMM exit before the guest answers; it is replaced once, and the command runs in the new one.
    /// </summary>
    [Fact]
    public async Task a_machine_whose_vmm_exits_before_hello_is_replaced_once()
    {
        kvm.RequireOrSkip();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.IdleSeconds = 0);
        var key = VmRig.NewKey(MachineKind.Person);
        var plant = await rig.RunAsync(key, "sudo rmdir /mnt && sudo ln -s /tmp /mnt && echo planted");
        plant.Stdout.ShouldBe("planted\n", plant.Stderr);
        var layer = await InodeAsync(rig.Folders(key).LayerImage);
        (await rig.Machines.ReapIdleAsync(Ct)).ShouldBe(1);

        var result = await rig.RunAsync(key, "echo ran");

        result.Stdout.ShouldBe("ran\n", "the machine whose guest could not come up was not replaced");
        rig.Launcher.Spawns.Count.ShouldBe(3, "the machine was not replaced exactly once (its boot, the failed wake, the new one)");
        (await rig.Launcher.Spawns[1].Vmm.Exited).Cause.ShouldBe(VmmEnd.ByItself, "control: the failed wake's VMM exited by itself");
        (await InodeAsync(rig.Folders(key).LayerImage)).ShouldNotBe(layer);
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>Row 6: a guest held past the Hello's bound with its VMM alive fails the command, and keeps the layer.</summary>
    [Fact]
    public async Task a_slow_hello_keeps_the_layer()
    {
        kvm.RequireOrSkip();
        var hold = new HelloHold();
        await using var rig = await VmRig.KvmAsync(kvm, delays: hold, change: s => s.IdleSeconds = 0);
        var key = VmRig.NewKey(MachineKind.Person);
        (await rig.RunAsync(key, "echo first > /workspace/f && sudo touch /var/t6-layer-marker")).ExitCode.ShouldBe(0);
        var layer = await InodeAsync(rig.Folders(key).LayerImage);
        (await rig.Machines.ReapIdleAsync(Ct)).ShouldBe(1);

        hold.Arm();
        var clock = Stopwatch.StartNew();
        (await Should.ThrowAsync<TimeoutException>(() => rig.RunAsync(key, "true"))).Message.ShouldBe(MicroVmBackend.NoAnswer);
        clock.Elapsed.ShouldBeGreaterThanOrEqualTo(MicroVmBackend.HelloTimeout - TimeSpan.FromMilliseconds(100));
        hold.Release();
        rig.Launcher.Spawns[^1].Vmm.Exited.IsCompleted.ShouldBeTrue("the held guest's VMM was left running");

        var next = await rig.RunAsync(key, "cat /workspace/f; test -e /var/t6-layer-marker && echo layer");
        next.Stdout.ShouldBe("first\nlayer\n", "a slow Hello cost the machine its layer");
        (await InodeAsync(rig.Folders(key).LayerImage)).ShouldBe(layer, "a slow Hello cost the machine its layer");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// Row 7: inside, the guest has its RAM and vCPUs; outside, its VMM has no capability, no new privileges, a seccomp filter, the kvm
    /// group, nice 10, oom_score_adj 500 and an empty environment; the machine's folders and sockets are 0700. And the start checks:
    /// KVM by its group, and bounds that do not fit refuse the start.
    /// </summary>
    [Fact]
    public async Task bounds_hold_and_privilege_is_none()
    {
        kvm.RequireOrSkip();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => (s.MemoryMb, s.Cpus) = (1024, 2));
        var key = VmRig.NewKey(MachineKind.Person);

        var inside = await rig.RunAsync(key, "nproc; while read -r k v u; do [ \"$k\" = MemTotal: ] && echo \"$v\"; done < /proc/meminfo");

        var lines = inside.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines[0].ShouldBe("2", "the guest has not its vCPUs");
        long.Parse(lines[1], System.Globalization.CultureInfo.InvariantCulture).ShouldBeInRange(800L * 1024, 1024L * 1024, "the guest has not its RAM");
        var pid = rig.Launcher.Spawns[^1].Vmm.Pid;
        var status = File.ReadAllLines($"/proc/{pid}/status").ToDictionary(l => l[..l.IndexOf(':')], l => l[(l.IndexOf(':') + 1)..].Trim());
        status["CapEff"].ShouldBe("0000000000000000");
        status["NoNewPrivs"].ShouldBe("1");
        status["Seccomp"].ShouldBe("2");
        status["Groups"].Split(' ', StringSplitOptions.RemoveEmptyEntries).ShouldContain(VmRig.KvmGid().ToString(System.Globalization.CultureInfo.InvariantCulture));
        var stat = File.ReadAllText($"/proc/{pid}/stat");
        stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[16].ShouldBe("10", "the VMM does not run at nice 10");
        File.ReadAllText($"/proc/{pid}/oom_score_adj").Trim().ShouldBe("500");
        File.ReadAllBytes($"/proc/{pid}/environ").ShouldBeEmpty("the VMM got an environment");
        var folders = rig.Folders(key);
        File.Exists(folders.BootSecretImage).ShouldBeFalse("the boot's secret is still on the host's disk after the guest answered");
        foreach (var path in new[] { folders.Root, folders.Disks, folders.Sock, folders.Host, folders.VsockSocket, folders.EgressSocket })
            (File.GetUnixFileMode(path) & (UnixFileMode)0x1FF).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, path);

        var gid = VmRig.KvmGid();
        KvmProbe.Check(gid).ShouldBeNull("control: this account can use /dev/kvm");
        KvmProbe.Check(gid + 1).ShouldBe(KvmProbe.WrongGroup(gid));
        KvmProbe.Check(gid, "/nonexistent/kvm").ShouldBe(KvmProbe.Unusable);
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>Row 8: a VMM killed under a command: the command is lost, one log line has the signal and no guest text, and the next command boots it.</summary>
    [Fact]
    public async Task a_vmm_killed_under_a_command_is_lost_logged_and_the_next_boots()
    {
        kvm.RequireOrSkip();
        await using var rig = await VmRig.KvmAsync(kvm);
        var key = VmRig.NewKey(MachineKind.Person);
        (await rig.RunAsync(key, "true")).ExitCode.ShouldBe(0);
        var first = rig.Launcher.Spawns[^1].Vmm;
        var command = rig.RunAsync(key, "echo guest-text-marker; sleep 60");
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);

        Process.GetProcessById(first.Pid).Kill();

        var result = await command.WaitAsync(Bound, Ct);
        result.End.ShouldBe(RunEnd.Lost, "a command whose machine was killed under it was not lost");
        await first.Exited.WaitAsync(Bound, Ct);
        List<(Microsoft.Extensions.Logging.LogLevel Level, string Text)> lines = [];
        for (var i = 0; i < 100 && lines.Count == 0; i++, await Task.Delay(50, Ct))
            lines = [.. rig.Log.Lines.Where(l => l.Text.Contains(key, StringComparison.Ordinal) && l.Text.Contains("ended:", StringComparison.Ordinal))];
        lines.ShouldHaveSingleItem().Text.ShouldContain("Killed, signal 9", Case.Sensitive, "the unasked end was not logged with its signal");
        rig.Log.Lines.ShouldNotContain(l => l.Text.Contains("guest-text-marker", StringComparison.Ordinal), "the log has what the guest wrote");

        var next = await rig.RunAsync(key, "echo again");
        next.Stdout.ShouldBe("again\n", "the next command did not boot the machine");
        rig.Launcher.Spawns[^1].Vmm.Pid.ShouldNotBe(first.Pid);
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// Row 9: a host stopped with a guest writing and syncing leaves no VMM and a stale <c>v</c> socket; a second host's first command
    /// boots the machine (the stale socket replaced), every synced file is there, and once it sleeps both disks are clean.
    /// </summary>
    [Fact]
    public async Task a_service_restart_ends_every_vm_and_the_next_boot_is_clean_and_a_stale_v_socket_is_replaced()
    {
        kvm.RequireOrSkip();
        var prefix = VmRig.NewPrefix();
        var key = VmRig.NewKey(MachineKind.Person);
        MachineFolders folders;
        int synced, pid;
        await using (var first = await VmRig.KvmAsync(kvm, prefix: prefix, cleanUp: false))
        {
            folders = first.Folders(key);
            (await first.RunAsync(key, "mkdir -p /workspace/w")).ExitCode.ShouldBe(0);
            _ = first.RunAsync(key, "i=0; while [ $i -lt 1000000 ]; do i=$((i+1)); echo $i > /workspace/w/$i; sync; done", seconds: 300);
            await Task.Delay(TimeSpan.FromSeconds(3), Ct);
            synced = int.Parse((await first.RunAsync(key, "ls /workspace/w | wc -l")).Stdout.Trim(), System.Globalization.CultureInfo.InvariantCulture) - 1;
            synced.ShouldBeGreaterThan(10, "control: the guest wrote and synced files");
            pid = first.Launcher.Spawns[^1].Vmm.Pid;
        }
        Directory.Exists($"/proc/{pid}").ShouldBeFalse("the host's end left a VMM running");
        Path.Exists(folders.VsockSocket).ShouldBeTrue("control: the killed VMM left its socket behind");

        await using var second = await VmRig.KvmAsync(kvm, prefix: prefix, change: s => s.IdleSeconds = 0);
        await second.StartPassAsync();
        var count = await second.RunAsync(key, "ls /workspace/w | wc -l");
        count.ExitCode.ShouldBe(0, count.Stderr);
        int.Parse(count.Stdout.Trim(), System.Globalization.CultureInfo.InvariantCulture).ShouldBeGreaterThanOrEqualTo(synced, "a synced file was lost");
        second.Launcher.Spawns.ShouldHaveSingleItem("the machine was not woken once on the second host");
        (await second.Machines.ReapIdleAsync(Ct)).ShouldBe(1, "control: the machine did not go to sleep");
        foreach (var image in new[] { folders.WorkspaceImage, folders.LayerImage })
        {
            var check = await Run.Async("/usr/sbin/e2fsck", ["-fn", image], TimeSpan.FromSeconds(120));
            check.Exit.ShouldBe(0, $"{Path.GetFileName(image)} is not clean:\n{check.Stdout}\n{check.Stderr}");
        }
        second.Audit().ShouldBeEmpty();
    }

    /// <summary>Row 10: deleting a workspace removes its folder whole (workspace, layer, undo points), and a scratch machine leaves nothing.</summary>
    [Fact]
    public async Task delete_removes_the_workspace_layer_and_undo_points_and_a_scratch_machine_leaves_nothing()
    {
        kvm.RequireOrSkip();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.IdleSeconds = 0);
        var key = VmRig.NewKey(MachineKind.Person);
        (await rig.RunAsync(key, "echo x > /workspace/x")).ExitCode.ShouldBe(0);
        var folders = rig.Folders(key);
        Directory.CreateDirectory(folders.Checkpoints);
        await File.WriteAllTextAsync(Path.Combine(folders.Checkpoints, "undo-planted.img"), "an undo point");

        await rig.Runner.DeleteWorkspaceAsync(key, Ct);

        Directory.Exists(folders.Root).ShouldBeFalse("the deleted workspace's folder is still there");
        rig.Launcher.Spawns[^1].Vmm.Exited.IsCompleted.ShouldBeTrue("the deleted workspace's machine is still running");

        var scratch = VmRig.NewKey(MachineKind.Scratch);
        (await rig.RunAsync(scratch, "echo s > /workspace/s")).ExitCode.ShouldBe(0);
        Directory.Exists(rig.Folders(scratch).Root).ShouldBeTrue("control: the scratch machine had a folder");
        await rig.Machines.ReapIdleAsync(Ct);
        Directory.Exists(rig.Folders(scratch).Root).ShouldBeFalse("the scratch machine left its folder behind");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// Row 19: a bash, an fstrim and the two scripts planted in a person's layer by its root are never what the host runs (guest-busy
    /// and guest-sleep run from the lower, through the lower's loader); and the group kill of a command past its timeout leaves the
    /// agent and the forwarder running.
    /// </summary>
    [Fact]
    public async Task host_scripts_run_from_the_lower_and_the_killer_spares_the_agent()
    {
        kvm.RequireOrSkip();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.IdleSeconds = 0);
        var key = VmRig.NewKey(MachineKind.Person);
        const string Marker = "/var/tmp/t6-planted";
        var plant = await rig.RunAsync(key, $$"""
            set -e
            sudo sh -c '
              w() { rm -f "$1"; printf "#!/run/meshstead/ro/usr/bin/bash\n[ \"\$EUID\" = 0 ] && echo %s >> {{Marker}}\n%s\n" "$2" "$3" > "$1"; chmod 0755 "$1"; }
              w /usr/bin/bash bash "exec /run/meshstead/ro/usr/bin/bash \"\$@\""
              w /usr/sbin/fstrim fstrim "exit 0"
              w /usr/local/libexec/meshstead/guest-busy guest-busy "echo 0"
              w /usr/local/libexec/meshstead/guest-sleep guest-sleep "echo o > /proc/sysrq-trigger"
            '
            echo planted
            """);
        plant.Stdout.ShouldBe("planted\n", plant.Stderr);

        (await rig.Machines.ReapIdleAsync(Ct)).ShouldBe(1, "control: the machine did not go to sleep (guest-busy, then guest-sleep)");
        var after = await rig.RunAsync(key, $"cat {Marker} 2>/dev/null; echo end");
        after.Stdout.ShouldBe("end\n", "a program the layer planted ran as root during guest-busy or guest-sleep");

        // A command past its timeout whose child ignores TERM: its group is killed, as root in a person's machine.
        var vmm = rig.Launcher.Spawns[^1].Vmm;
        var stuck = await rig.RunAsync(key, "trap '' TERM; sleep 100 & wait", seconds: 3);
        stuck.End.ShouldBe(RunEnd.TimedOut);
        var alive = await rig.RunAsync(key, "ps -eo uid=,args= | while read -r uid args; do [ \"$uid\" = 10002 ] && echo forwarder; done | head -1; echo ok");
        alive.Stdout.ShouldBe("forwarder\nok\n", "the group kill took the forwarder (or the agent) with it");
        vmm.Exited.IsCompleted.ShouldBeFalse("the group kill ended the machine: it took the agent with it");
        rig.Launcher.Spawns[^1].Vmm.ShouldBeSameAs(vmm);
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>The kit's shared files, hard-linked into <paramref name="vm"/>'s own shared folder (one file system: the kit's).</summary>
    private static void LinkShared(string kit, string vm)
    {
        foreach (var file in new[] { "root.img", "root.json", "bin/cloud-hypervisor", "bin/vmlinux", "bin/versions.env" })
        {
            var target = Path.Combine(MachineFolders.Shared(vm), file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (file == "root.json") File.Copy(Path.Combine(MachineFolders.Shared(kit), file), target);
            else Link(Path.Combine(MachineFolders.Shared(kit), file), target);
        }
    }

    private static void Link(string from, string to)
    {
        var run = Run.Async("/usr/bin/ln", ["--", from, to], TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        run.ShouldSucceed("ln");
    }

    /// <summary>The file's identity: its inode and its birth time (a new file may get a freed inode's number again).</summary>
    private static async Task<string> InodeAsync(string path) =>
        (await Run.Async("/usr/bin/stat", ["-c", "%i %w", path], TimeSpan.FromSeconds(10))).Stdout.Trim();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}

/// <summary>Rows that need no KVM: the machine's shared files' paths, and the backend's start checks.</summary>
public sealed class VmStartTests
{
    /// <summary>Row 15 (its argv half; the read-only bind of the folder is the service image's step): the backend's VMM, kernel and root disk sit in the shared folder.</summary>
    [Fact]
    public async Task the_root_and_kernel_paths_sit_under_the_read_only_folder()
    {
        var fake = new FakeLauncher();
        await using var rig = await VmRig.FakeAsync(fake, TimeProvider.System);
        (await rig.RunAsync(VmRig.NewKey(MachineKind.Person), "true")).End.ShouldBe(RunEnd.Exited);

        var argv = VmmArgv.For(fake.Spawned.ShouldHaveSingleItem().Spec).ToList();
        var shared = Path.Join(rig.VmDirectory, "shared") + "/";
        argv[0].ShouldBe(shared + "bin/cloud-hypervisor");
        argv[argv.IndexOf("--kernel") + 1].ShouldBe(shared + "bin/vmlinux");
        var disks = argv.Where(a => a.StartsWith("path=", StringComparison.Ordinal)).ToList();
        disks[0].ShouldStartWith("path=" + shared + "root.img,readonly=on");
        disks.Skip(1).ShouldAllBe(d => d.StartsWith($"path={rig.VmDirectory}/k/", StringComparison.Ordinal));
    }

    /// <summary>
    /// A new workspace image holds nothing at its root: no <c>lost+found</c> (root's, 0700), which the agent could not read, so its
    /// workspace would not measure or zip whole.
    /// </summary>
    [Fact]
    public async Task a_new_image_has_an_empty_root()
    {
        var image = Path.Combine(SandboxEgressArgs.NewFolder(), "workspace.img");
        await MachineFolders.CreateSparseExt4(image, 1, ownerUid: 10001);
        var listing = await Run.Async(KvmFixture.Debugfs, ["-R", "ls -p /", image], TimeSpan.FromSeconds(30));
        listing.Exit.ShouldBe(0);
        listing.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('/')[5]).Order(StringComparer.Ordinal).ToList()
            .ShouldBe([".", ".."], "a new workspace image is not empty");
        var check = await Run.Async("/usr/sbin/e2fsck", ["-fn", image], TimeSpan.FromSeconds(60));
        check.Exit.ShouldBe(0, check.Stdout + check.Stderr);
    }

    /// <summary>
    /// Row 7's start half: the container's bounds are read as the doctor's check 4 has them, and a backend whose bounds do not fit (or
    /// whose KVM is not its own) does not start: the host stops with the check's sentence.
    /// </summary>
    [Fact]
    public async Task the_backend_refuses_to_start_without_kvm_or_bounds_that_fit()
    {
        var folder = SandboxEgressArgs.NewFolder();
        void Write(string max, string swap, string cpu)
        {
            File.WriteAllText(Path.Combine(folder, "memory.max"), max + "\n");
            File.WriteAllText(Path.Combine(folder, "memory.swap.max"), swap + "\n");
            File.WriteAllText(Path.Combine(folder, "cpu.max"), cpu + "\n");
        }
        var settings = new SandboxSettings { TotalMemoryMb = 4096 };
        Write("max", "0", "200000 100000");
        ContainerBounds.Check(settings, folder).Refusal.ShouldBe(ContainerBounds.NoRoom, "a container with no memory cap");
        Write(((4096L + 511) * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture), "0", "200000 100000");
        ContainerBounds.Check(settings, folder).Refusal.ShouldBe(ContainerBounds.NoRoom, "a cap that leaves the service less than 512 MiB");
        Write(((4096L + 512) * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture), "max", "200000 100000");
        ContainerBounds.Check(settings, folder).Refusal.ShouldBe(ContainerBounds.NoRoom, "a cap with swap");
        Write(((4096L + 512) * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture), "0", "max 100000");
        var fits = ContainerBounds.Check(settings, folder);
        fits.Refusal.ShouldBeNull("control: a cap that fits");
        fits.Warnings.ShouldBe([ContainerBounds.NoCpuCap]);
        ContainerBounds.Check(new SandboxSettings { TotalMemoryMb = 0 }, folder).Refusal.ShouldBe(ContainerBounds.NoRoom, "no total to sum the machines against");

        foreach (var (kvmProblem, bounds, sentence) in new (string?, BoundsReport, string)[]
        {
            (null, new BoundsReport(ContainerBounds.NoRoom, []), ContainerBounds.NoRoom),
            (KvmProbe.WrongGroup(991), new BoundsReport(null, []), KvmProbe.WrongGroup(991)),
        })
        {
            var launcher = new FakeLauncher();
            var egress = SandboxEgressArgs.NewFolder();
            var s = new SandboxSettings
            {
                Token = new string('t', SandboxSettings.MinTokenLength), Backend = SandboxSettings.BackendMicroVm, EgressDirectory = egress,
                EgressToken = SandboxEgressArgs.Token, EgressCore = "127.0.0.1:9", Prefix = VmRig.NewPrefix(),
            };
            var options = Microsoft.Extensions.Options.Options.Create(s);
            await using var sockets = new EgressSockets(options, new VmEgressPlacement(s), TimeProvider.System,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<EgressSockets>.Instance);
            var runner = new MicroVmSandboxRunner(options, sockets, new NoRunnerDelays(), TimeProvider.System,
                new TestMicroVmHost(launcher, _ => kvmProblem, bounds), new LogLines());
            (await Should.ThrowAsync<InvalidOperationException>(() => runner.StartAsync(CancellationToken.None))).Message.ShouldBe(sentence);
            Should.Throw<InvalidOperationException>(() => runner.Machines, "a refused start was half made");
            launcher.Spawned.ShouldBeEmpty();
        }
    }
}
