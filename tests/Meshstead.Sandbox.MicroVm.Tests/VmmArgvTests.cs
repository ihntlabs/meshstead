using Meshstead.Sandbox.MicroVm;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// The VMM's argv and its folders, with no KVM (plan T1, row 11; these run everywhere). Under D3 (option B) the VMM runs in the
/// service's own container, so the service's VM folder is the VMM's: one path map (T2), and every path in the argv is in it.
/// </summary>
public sealed class VmmArgvTests : IDisposable
{
    private const string Vm = "/run/meshstead-egress/vm";
    private const string Prefix = "meshstead-ws";
    private const string Key = "p-0123456789abcdef0123456789abcdef-alice";

    private static readonly MachineFolders Folders = MachineFolders.For(Vm, Prefix, Key);
    private readonly List<string> _temp = [];

    private static VmmSpec Machine(GuestProfile profile = GuestProfile.Person) =>
        new(Folders, profile, Cpus: 2, MemoryMb: 2048, PidsLimit: 1024, TmpfsMb: 512);

    [Fact]
    public void the_vmm_argv_is_pinned()
    {
        var id = Folders.Id16;
        VmmArgv.For(Machine()).ShouldBe(
        [
            $"{Vm}/shared/bin/cloud-hypervisor",
            "--kernel", $"{Vm}/shared/bin/vmlinux",
            "--cmdline", "root=/dev/vda ro rootfstype=ext4 init=/usr/local/libexec/meshstead/guest-init quiet panic=-1 meshstead.profile=person meshstead.memory=2048 meshstead.pids=1024 meshstead.tmp=512",
            "--cpus", "boot=2",
            "--memory", "size=2048M",
            "--balloon", "size=0,free_page_reporting=on",
            "--rng", "src=/dev/urandom",
            "--disk",
            $"path={Vm}/shared/root.img,readonly=on,direct=on,image_type=raw",
            $"path={Vm}/k/{id}/disks/workspace.img,direct=on,image_type=raw",
            $"path={Vm}/k/{id}/disks/layer.img,direct=on,image_type=raw",
            $"path={Vm}/k/{id}/host/boot-secret,readonly=on,image_type=raw,serial=meshstead-boot",
            "--vsock", $"cid=3,socket={Vm}/k/{id}/sock/v",
            "--seccomp", "true",
            "--landlock",
            "--event-monitor", "fd=1",
            "--serial", "off",
            "--console", "off",
        ]);
    }

    /// <summary>What a machine's argv must never have, for every profile; and only the probe has a serial port.</summary>
    [Theory]
    [InlineData(GuestProfile.Person)]
    [InlineData(GuestProfile.Room)]
    [InlineData(GuestProfile.Scratch)]
    [InlineData(GuestProfile.Probe)]
    public void a_machine_has_no_network_no_api_socket_and_only_vm_folder_paths(GuestProfile profile)
    {
        var argv = VmmArgv.For(Machine(profile) with { Layer = profile is GuestProfile.Person or GuestProfile.Room }).ToList();
        argv.Where(a => a.Contains('/', StringComparison.Ordinal) && !a.StartsWith("src=/dev/", StringComparison.Ordinal)
                        && !a.StartsWith("root=", StringComparison.Ordinal))
            .ShouldAllBe(a => a.Contains(Vm + "/", StringComparison.Ordinal));
        foreach (var flag in new[] { "--net", "--api-socket", "--fs", "--device", "--pmem", "--user-device", "--vdpa", "--debug-console" })
            argv.ShouldNotContain(flag);
        argv.ShouldContain("--landlock");
        argv[argv.IndexOf("--seccomp") + 1].ShouldBe("true");
        argv[argv.IndexOf("--console") + 1].ShouldBe("off");
        argv[argv.IndexOf("--serial") + 1].ShouldBe(profile == GuestProfile.Probe ? "tty" : "off");
        // The root, the workspace, the layer for a kept machine, and last the boot secret's read-only disk.
        argv.Count(a => a.StartsWith("path=", StringComparison.Ordinal)).ShouldBe(profile is GuestProfile.Person or GuestProfile.Room ? 4 : 3);
        argv.Last(a => a.StartsWith("path=", StringComparison.Ordinal)).ShouldBe($"path={Folders.BootSecretImage},readonly=on,image_type=raw,serial=meshstead-boot");
    }

    /// <summary>
    /// What every VM shares (the VMM, the kernel, the root image) is in the shared folder, which T6 mounts read-only into the service:
    /// cloud-hypervisor's landlock grants "rw" on every disk path, the root image's too, so only that mount keeps an escaped VMM from
    /// rewriting the root every VM boots. What a machine writes (its disks, its sockets) is never in it. (T6 extends this row to the
    /// read-only mount.)
    /// </summary>
    [Fact]
    public void the_shared_files_sit_in_the_shared_folder()
    {
        var argv = VmmArgv.For(Machine()).ToList();
        var shared = Vm + "/shared/";
        argv[0].ShouldStartWith(shared);
        argv[argv.IndexOf("--kernel") + 1].ShouldStartWith(shared);
        var disks = argv.Where(a => a.StartsWith("path=", StringComparison.Ordinal)).ToList();
        disks[0].ShouldStartWith("path=" + shared);
        disks[0].ShouldContain("readonly=on");
        disks.Skip(1).ShouldAllBe(d => d.StartsWith($"path={Vm}/k/", StringComparison.Ordinal) && !d.Contains("/shared/", StringComparison.Ordinal));
        argv[argv.IndexOf("--vsock") + 1].ShouldNotContain("/shared/");
        MachineFolders.Shared(Vm).ShouldBe(Vm + "/shared");
        Folders.Root.ShouldNotStartWith(MachineFolders.Shared(Vm));
    }

    /// <summary>A program the backend runs gets none of the service's environment (its tokens live there).</summary>
    [Fact]
    public async Task a_host_command_sees_none_of_the_services_environment()
    {
        const string Sentinel = "MESHSTEAD_T1_SENTINEL_ENV";
        Environment.SetEnvironmentVariable(Sentinel, "leaked");
        try
        {
            var run = await HostCommand.RunAsync("/usr/bin/env", [], TimeSpan.FromSeconds(10), CancellationToken.None);
            run.ExitCode.ShouldBe(0);
            run.Stdout.ShouldNotContain(Sentinel);
            run.Stdout.Trim().ShouldBeEmpty("the child had an environment:\n" + run.Stdout);
            var named = await HostCommand.RunAsync("/usr/bin/env", [], TimeSpan.FromSeconds(10), CancellationToken.None,
                new Dictionary<string, string> { ["ONLY_THIS"] = "1" });
            named.Stdout.Trim().ShouldBe("ONLY_THIS=1");
        }
        finally
        {
            Environment.SetEnvironmentVariable(Sentinel, null);
        }
    }

    /// <summary>No key text in a folder, the VMM's argv, its kernel command line or the launcher's whole spawn argv.</summary>
    [Fact]
    public void no_key_text_in_names_or_argv()
    {
        var spec = Machine() with { TestDisk = true };
        Should.Throw<ArgumentException>(() => MachineFolders.For(Vm, Prefix, "not-a-key"));
        var everything = new List<string> { Folders.Root, Folders.Disks, Folders.Sock, Folders.Host, VmmArgv.KernelCommandLine(spec) };
        everything.AddRange(VmmProcess.SpawnArgv(spec));
        foreach (var piece in new[] { Key, "alice", "private-key" })
            everything.ShouldNotContain(s => s.Contains(piece, StringComparison.Ordinal), $"'{piece}' appeared");

        Folders.Id16.ShouldMatch("^[0-9a-f]{16}$");
        MachineFolders.Id16Of(Prefix, Key).ShouldBe(Folders.Id16);
        MachineFolders.Id16Of(Prefix, Key + "x").ShouldNotBe(Folders.Id16);
        MachineFolders.Id16Of("other", Key).ShouldNotBe(Folders.Id16);
        Should.Throw<ArgumentException>(() => MachineFolders.Id16Of("bad prefix;", Key));
    }

    [Fact]
    public void a_test_disk_needs_the_layer() =>
        Should.Throw<ArgumentException>(() => VmmArgv.For(Machine() with { Layer = false, TestDisk = true }));

    /// <summary>
    /// A person's or a room's machine has its layer: its guest mounts /dev/vdc as the layer, and without one the disk there would be
    /// the boot secret's. Scratch and the probe go without (their upper is a tmpfs).
    /// </summary>
    [Theory]
    [InlineData(GuestProfile.Person, true)]
    [InlineData(GuestProfile.Room, true)]
    [InlineData(GuestProfile.Scratch, false)]
    [InlineData(GuestProfile.Probe, false)]
    public void a_kept_machine_needs_its_layer(GuestProfile profile, bool refused)
    {
        var without = Machine(profile) with { Layer = false };
        if (refused) Should.Throw<ArgumentException>(() => VmmArgv.For(without));
        else VmmArgv.For(without).Count(a => a.StartsWith("path=", StringComparison.Ordinal)).ShouldBe(3);
    }

    [Fact]
    public void machine_folders_are_0700_and_split_by_writer()
    {
        var vm = NewFolder();
        var folders = MachineFolders.For(vm, Prefix, Key);
        folders.Create();
        foreach (var dir in new[] { folders.Root, folders.Disks, folders.Sock, folders.Host })
            File.GetUnixFileMode(dir).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, dir);
        Path.GetDirectoryName(folders.WorkspaceImage).ShouldBe(folders.Disks);
        Path.GetDirectoryName(folders.LayerImage).ShouldBe(folders.Disks);
        Path.GetDirectoryName(folders.VsockSocket).ShouldBe(folders.Sock);
        folders.EgressSocket.ShouldBe(folders.VsockSocket + "_3128");
    }

    /// <summary>
    /// A new workspace image is sparse (it holds only mkfs's metadata, not its inode tables) and its root folder is the agent's.
    /// Needs e2fsprogs (mkfs.ext4 and debugfs); skipped without them.
    /// </summary>
    [Fact]
    public async Task a_new_workspace_image_is_sparse_and_the_agents()
    {
        Assert.SkipUnless(File.Exists(MachineFolders.MkfsExt4) && File.Exists(KvmFixture.Debugfs), "e2fsprogs (mkfs.ext4, debugfs) is not installed here.");
        var image = Path.Combine(NewFolder(), "workspace.img");
        await MachineFolders.CreateSparseExt4(image, 64, ownerUid: 10001);
        File.Exists(image + ".partial").ShouldBeFalse();
        File.GetUnixFileMode(image).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        new FileInfo(image).Length.ShouldBe(64L << 30);
        var stat = await Run.Async(KvmFixture.Debugfs, ["-R", "stat /", image], TimeSpan.FromSeconds(30));
        System.Text.RegularExpressions.Regex.IsMatch(stat.Stdout, @"User:\s+10001\s+Group:\s+10001\s").ShouldBeTrue(stat.Stdout);
        var allocated = (await Run.Async("/usr/bin/du", ["-k", image], TimeSpan.FromSeconds(10))).Stdout.Split('\t')[0];
        long.Parse(allocated, System.Globalization.CultureInfo.InvariantCulture).ShouldBeLessThan(200 * 1024, $"{allocated} KiB allocated for an empty 64 GiB workspace");
        await Should.ThrowAsync<IOException>(() => MachineFolders.CreateSparseExt4(image, 1));
    }

    private string NewFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "mstest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        _temp.Add(folder);
        return folder;
    }

    public void Dispose()
    {
        foreach (var f in _temp) Directory.Delete(f, recursive: true);
    }
}
