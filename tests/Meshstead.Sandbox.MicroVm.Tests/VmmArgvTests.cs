using Meshstead.Sandbox.MicroVm;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// The VMM's argv, its unit and its folders, with no KVM (plan T1, row 11; these run everywhere). The fixture's service and host
/// folders differ, as in Compose (the service sees the VM folder under its own mount), so a service path in the argv is caught.
/// </summary>
public sealed class VmmArgvTests : IDisposable
{
    private const string Service = "/run/meshstead-egress/vm";
    private const string Host = "/srv/meshstead/egress/vm";
    private const string Prefix = "meshstead-ws";
    private const string Key = "p-0123456789abcdef0123456789abcdef-alice";

    private static readonly PathMap Paths = new(Service, Host);
    private static readonly MachineFolders Folders = MachineFolders.For(Service, Prefix, Key);
    private readonly List<string> _temp = [];

    private static VmmSpec Machine(GuestProfile profile = GuestProfile.Person) =>
        new(Folders, profile, Cpus: 2, MemoryMb: 2048, PidsLimit: 1024, TmpfsMb: 512);

    [Fact]
    public void the_vmm_argv_is_pinned()
    {
        var id = Folders.Id16;
        VmmArgv.For(Machine(), Paths).ShouldBe(
        [
            $"{Host}/shared/bin/cloud-hypervisor",
            "--kernel", $"{Host}/shared/bin/vmlinux",
            "--cmdline", "root=/dev/vda ro rootfstype=ext4 init=/usr/local/libexec/meshstead/guest-init quiet panic=-1 meshstead.profile=person meshstead.memory=2048 meshstead.pids=1024 meshstead.tmp=512",
            "--cpus", "boot=2",
            "--memory", "size=2048M",
            "--balloon", "size=0,free_page_reporting=on",
            "--rng", "src=/dev/urandom",
            "--disk",
            $"path={Host}/shared/root.img,readonly=on,direct=on,image_type=raw",
            $"path={Host}/k/{id}/disks/workspace.img,direct=on,image_type=raw",
            $"path={Host}/k/{id}/disks/layer.img,direct=on,image_type=raw",
            "--vsock", $"cid=3,socket={Host}/k/{id}/sock/v",
            "--seccomp", "true",
            "--landlock",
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
    public void a_machine_has_no_network_no_api_socket_and_only_host_paths(GuestProfile profile)
    {
        var argv = VmmArgv.For(Machine(profile) with { Layer = profile is GuestProfile.Person or GuestProfile.Room }, Paths).ToList();
        argv.ShouldNotContain(a => a.Contains(Service, StringComparison.Ordinal), "a service path reached the VMM's argv");
        argv.Where(a => a.Contains('/', StringComparison.Ordinal) && !a.StartsWith("src=/dev/", StringComparison.Ordinal)
                        && !a.StartsWith("root=", StringComparison.Ordinal))
            .ShouldAllBe(a => a.Contains(Host, StringComparison.Ordinal));
        foreach (var flag in new[] { "--net", "--api-socket", "--fs", "--device", "--pmem", "--user-device", "--vdpa", "--debug-console" })
            argv.ShouldNotContain(flag);
        argv.ShouldContain("--landlock");
        argv[argv.IndexOf("--seccomp") + 1].ShouldBe("true");
        argv[argv.IndexOf("--console") + 1].ShouldBe("off");
        argv[argv.IndexOf("--serial") + 1].ShouldBe(profile == GuestProfile.Probe ? "tty" : "off");
        argv.Count(a => a.StartsWith("path=", StringComparison.Ordinal)).ShouldBe(profile is GuestProfile.Person or GuestProfile.Room ? 3 : 2);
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
        var argv = VmmArgv.For(Machine(), Paths).ToList();
        var shared = Host + "/shared/";
        argv[0].ShouldStartWith(shared);
        argv[argv.IndexOf("--kernel") + 1].ShouldStartWith(shared);
        var disks = argv.Where(a => a.StartsWith("path=", StringComparison.Ordinal)).ToList();
        disks[0].ShouldStartWith("path=" + shared);
        disks[0].ShouldContain("readonly=on");
        disks.Skip(1).ShouldAllBe(d => d.StartsWith($"path={Host}/k/", StringComparison.Ordinal) && !d.Contains("/shared/", StringComparison.Ordinal));
        argv[argv.IndexOf("--vsock") + 1].ShouldNotContain("/shared/");
        MachineFolders.Shared(Service).ShouldBe(Service + "/shared");
        Folders.Root.ShouldNotStartWith(MachineFolders.Shared(Service));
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

    /// <summary>D3-ONLY, TO BE DELETED IN T6 with VmmUnit: the transient unit's properties (option B has no unit).</summary>
    [Fact]
    public void the_unit_properties_are_pinned()
    {
        VmmUnit.Properties(Machine()).ShouldBe(
        [
            "MemoryMax=2304M",
            "MemorySwapMax=0",
            "TasksMax=64",
            "CPUQuota=200%",
            "NoNewPrivileges=yes",
            "UMask=0077",
            "KillMode=mixed",
            "TimeoutStopSec=5",
        ]);
        VmmUnit.Properties(Machine() with { Cpus = 1.5, MemoryMb = 1024, RuntimeMaxSeconds = 10 })
            .ShouldBe(["MemoryMax=1280M", "MemorySwapMax=0", "TasksMax=64", "CPUQuota=150%", "NoNewPrivileges=yes", "UMask=0077",
                "KillMode=mixed", "TimeoutStopSec=5", "RuntimeMaxSec=10"]);

        var unit = VmmUnit.Name(Prefix, Folders.Id16);
        unit.ShouldBe($"meshstead-vm-meshstead-ws-{Folders.Id16}.service");
        VmmUnit.RunArguments(unit, VmmUnit.Properties(Machine()), VmmArgv.For(Machine(), Paths)).Take(13).ShouldBe(
        [
            "--user", "--quiet", "--collect", "--service-type=exec", "--unit=" + unit,
            "--property=MemoryMax=2304M", "--property=MemorySwapMax=0", "--property=TasksMax=64", "--property=CPUQuota=200%",
            "--property=NoNewPrivileges=yes", "--property=UMask=0077", "--property=KillMode=mixed", "--property=TimeoutStopSec=5",
        ]);
    }

    /// <summary>No key text in a unit name, a folder, the VMM's argv, the kernel command line or systemd-run's argv.</summary>
    [Fact]
    public void no_key_text_in_names_or_argv()
    {
        var unit = VmmUnit.Name(Prefix, Folders.Id16);
        var spec = Machine() with { TestDisk = true, RuntimeMaxSeconds = 30 };
        Should.Throw<ArgumentException>(() => MachineFolders.For(Service, Prefix, "not-a-key"));
        var everything = new List<string> { unit, Folders.Root, Folders.Disks, Folders.Sock, Folders.Host, VmmArgv.KernelCommandLine(spec) };
        everything.AddRange(VmmUnit.RunArguments(unit, VmmUnit.Properties(spec), VmmArgv.For(spec, Paths)));
        foreach (var piece in new[] { Key, "alice", "private-key" })
            everything.ShouldNotContain(s => s.Contains(piece, StringComparison.Ordinal), $"'{piece}' appeared");

        Folders.Id16.ShouldMatch("^[0-9a-f]{16}$");
        MachineFolders.Id16Of(Prefix, Key).ShouldBe(Folders.Id16);
        MachineFolders.Id16Of(Prefix, Key + "x").ShouldNotBe(Folders.Id16);
        MachineFolders.Id16Of("other", Key).ShouldNotBe(Folders.Id16);
        Should.Throw<ArgumentException>(() => VmmUnit.Name("bad prefix;", Folders.Id16));
        Should.Throw<ArgumentException>(() => VmmUnit.Name(Prefix, Key));
    }

    [Fact]
    public void a_path_outside_the_vm_folder_is_refused_and_a_test_disk_needs_the_layer()
    {
        Should.Throw<ArgumentException>(() => Paths.ToHost("/run/meshstead-egress/other/x"));
        Should.Throw<ArgumentException>(() => Paths.ToHost("/run/meshstead-egress/vm/../vm2/x"));
        Paths.ToHost(Service + "/k/x").ShouldBe(Host + "/k/x");
        Should.Throw<ArgumentException>(() => VmmArgv.For(Machine() with { Layer = false, TestDisk = true }, Paths));
        Should.Throw<ArgumentException>(() => VmmArgv.For(new VmmSpec(MachineFolders.For("/elsewhere", Prefix, Key), GuestProfile.Person, 2, 2048, 1024, 512), Paths));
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
