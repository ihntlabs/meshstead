using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Meshstead.GuestProtocol;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.MicroVm;
using Meshstead.TestSupport;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// The microVM doctor (the plan's section 6, rows 1 and 3), on stand-ins, so every row runs everywhere (no KVM): each cheap check fails with
/// its own sentence and NO machine has been booted by then; the probe boot is bounded and its VMM killed and reaped, has no serial and no
/// console, and its Hello protocol is compared with <c>root.json</c>'s. The kit is a VM folder of the test's own: a stand-in VMM that
/// sleeps (or the fake guest), a kernel file, a root image file, the pins that match them, and a <c>root.json</c> of this protocol.
/// </summary>
public sealed class MicroVmDoctorTests : IDisposable
{
    private const string Sleeper = "#!/bin/sh\nexec /bin/sleep 300\n";
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private readonly List<string> _folders = [];
    private readonly List<int> _pids = [];

    public void Dispose()
    {
        // Only what a row spawned (by its exact pid) and the folders it made.
        foreach (var pid in _pids.Where(p => Directory.Exists($"/proc/{p}")))
            try { Process.GetProcessById(pid).Kill(); } catch (Exception e) when (e is InvalidOperationException or ArgumentException) { }
        foreach (var folder in _folders.Where(Directory.Exists)) Directory.Delete(folder, recursive: true);
    }

    /// <summary>A VM folder that passes the cheap checks, the settings that use it, a cgroup folder that fits and a device file.</summary>
    private sealed class Kit
    {
        public required SandboxSettings Settings { get; init; }
        public required string Cgroup { get; init; }
        public required string Device { get; set; }
        /// <summary>False: the KVM check passes (the control); true: the product's own <see cref="KvmProbe"/> reads <see cref="Device"/>.</summary>
        public bool RealKvm { get; set; }
        public string Vm => Settings.VmFolder;
        public string Bin => Path.Combine(Vm, "shared", "bin");
        public string Shared => Path.Combine(Vm, "shared");
        public string EngineSocket => Settings.Endpoint["unix://".Length..];
    }

    private sealed class Host(Kit kit, IVmmLauncher launcher) : IMicroVmHost
    {
        public string? KvmProblem(SandboxSettings settings) => kit.RealKvm ? KvmProbe.Check(settings.KvmGid, kit.Device) : null;
        public BoundsReport Bounds(SandboxSettings settings) => ContainerBounds.Check(settings, kit.Cgroup);
        public IVmmLauncher Launcher => launcher;
    }

    private static void Write(string path, string text, UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite)
    {
        File.WriteAllText(path, text);
        File.SetUnixFileMode(path, mode);
    }

    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string RootJson(string protocolLabel) =>
        $$"""{"imageId":"{{VmRig.FakeImageId}}","labels":{"meshstead.guest":"1","meshstead.guest-root":"1","meshstead.system-paths":"root"{{protocolLabel}}},"env":["{{VmRig.FakePath}}"]}""" + "\n";

    private static string Protocol(int n) => $",\"meshstead.guest-protocol\":\"{n.ToString(CultureInfo.InvariantCulture)}\"";

    private Kit NewKit(string ch = Sleeper)
    {
        var egress = SandboxEgressArgs.NewFolder();
        var scratch = Path.Combine(Path.GetTempPath(), "msdoc-" + Guid.NewGuid().ToString("N")[..10]);
        _folders.AddRange([egress, scratch]);
        Directory.CreateDirectory(Path.Combine(scratch, "engine"));
        Directory.CreateDirectory(Path.Combine(scratch, "cgroup"));
        var device = Path.Combine(scratch, "kvm");
        Write(device, "");
        var settings = new SandboxSettings
        {
            Token = new string('t', SandboxSettings.MinTokenLength),
            Backend = SandboxSettings.BackendMicroVm,
            EgressDirectory = egress,
            Endpoint = "unix://" + Path.Combine(scratch, "engine", "podman.sock"),
            Prefix = "msdoc-" + Guid.NewGuid().ToString("N")[..8],
            TotalMemoryMb = 1024,
            KvmGid = (int)HostStat.Of(device)!.Value.Gid,
        };
        var kit = new Kit { Settings = settings, Cgroup = Path.Combine(scratch, "cgroup"), Device = device };
        Directory.CreateDirectory(kit.Bin, Private);
        File.SetUnixFileMode(kit.Vm, Private);
        Write(Path.Combine(kit.Bin, "cloud-hypervisor"), ch, Private);
        Write(Path.Combine(kit.Bin, "vmlinux"), "a kernel");
        Write(Path.Combine(kit.Bin, "versions.env"),
            $"# pins\nCH_VERSION=v0\nCH_SHA256_X86_64={Sha(ch)}\nCH_SHA256_AARCH64={Sha(ch)}\nKERNEL_VERSION=k0\nKERNEL_SHA256_X86_64={Sha("a kernel")}\nKERNEL_SHA256_AARCH64={Sha("a kernel")}\n");
        Write(Path.Combine(kit.Shared, "root.img"), "a root image");
        Write(Path.Combine(kit.Shared, "root.json"), RootJson(Protocol(GuestWire.Version)));
        // A cgroup that fits TotalMemoryMb + 512 MiB with no swap and caps the CPU.
        Write(Path.Combine(kit.Cgroup, "memory.max"), ((1024L + 512) * 1024 * 1024).ToString(CultureInfo.InvariantCulture));
        Write(Path.Combine(kit.Cgroup, "memory.swap.max"), "0");
        Write(Path.Combine(kit.Cgroup, "cpu.max"), "200000 100000");
        return kit;
    }

    private async Task<(string? Problem, RecordingLauncher Launcher)> CheckAsync(Kit kit, IVmmLauncher launcher, TimeSpan? limit = null)
    {
        var recording = new RecordingLauncher(launcher);
        try
        {
            return (await new MicroVmDoctor(new Host(kit, recording), limit).CheckAsync(kit.Settings, TestContext.Current.CancellationToken), recording);
        }
        finally
        {
            _pids.AddRange(recording.Spawns.Select(s => s.Vmm.Pid));
        }
    }

    private static FakeLauncher Fake(Action<FakeVmm>? configure = null) => new() { Configure = configure };

    // ---- the control, and the order ---------------------------------------------------------------------------------

    /// <summary>With every cheap check passing the doctor boots the probe machine once: scratch workspace, no layer, killed and reaped, its folder gone.</summary>
    [Fact]
    public async Task a_good_kit_passes_every_check_and_boots_the_probe_once()
    {
        var kit = NewKit();
        var fake = Fake();
        var (problem, launcher) = await CheckAsync(kit, fake);

        problem.ShouldBeNull();
        var (spec, vmm) = launcher.Spawns.ShouldHaveSingleItem();
        (spec.Profile, spec.Layer).ShouldBe((GuestProfile.Probe, false));
        fake.Spawned.ShouldHaveSingleItem().Killed.ShouldBeTrue("the probe's VMM was left running");
        vmm.Exited.IsCompleted.ShouldBeTrue();
        Directory.Exists(spec.Folders.Root).ShouldBeFalse("the probe's machine folder was left behind");
    }

    /// <summary>
    /// Each cheap check fails with ITS sentence, and by then no machine has been booted: the probe comes after every other check. The
    /// control above passes with the same kit, so each row fails of its own cause.
    /// </summary>
    [Theory]
    [InlineData("no VM folder")]
    [InlineData("a 0755 folder")]
    [InlineData("a long path")]
    [InlineData("a kvm gid the service was not given")]
    [InlineData("no /dev/kvm")]
    [InlineData("a /dev/kvm of the wrong API version")]
    [InlineData("a /dev/kvm of group 0")]
    [InlineData("a memory cap of max")]
    [InlineData("a memory cap below the machines' total")]
    [InlineData("no total memory set")]
    [InlineData("swap allowed")]
    [InlineData("a wrong cloud-hypervisor checksum")]
    [InlineData("a wrong kernel checksum")]
    [InlineData("no versions.env")]
    [InlineData("no root image")]
    [InlineData("an old guest protocol")]
    [InlineData("a root.json with no guest protocol")]
    [InlineData("a reachable engine socket")]
    public async Task each_cheap_check_fails_with_its_sentence_before_any_machine_is_booted(string row)
    {
        var kit = NewKit();
        Socket? engine = null;
        var expected = row switch
        {
            "no VM folder" => Break(() => Directory.Delete(kit.Vm, recursive: true), MicroVmDoctor.NotSetUp),
            "a 0755 folder" => Break(() => File.SetUnixFileMode(kit.Vm, (UnixFileMode)Convert.ToInt32("755", 8)), MicroVmDoctor.NotPrivate(kit.Vm)),
            "a long path" => Break(() => kit.Settings.VmDirectory = Path.Combine(kit.Settings.EgressDirectory, "vm", new string('d', 90)),
                MicroVmSettings.TooLong(Encoding.UTF8.GetByteCount(Path.Join(kit.Settings.EgressDirectory, "vm", new string('d', 90), "k", new string('0', 16), "sock", "v_3128")))),
            "a kvm gid the service was not given" => Break(() => (kit.RealKvm, kit.Settings.KvmGid) = (true, kit.Settings.KvmGid + 1),
                KvmProbe.WrongGroup(HostStat.Of(kit.Device)!.Value.Gid)),
            "no /dev/kvm" => Break(() => (kit.RealKvm, kit.Device) = (true, kit.Device + "-missing"), KvmProbe.Unusable),
            "a /dev/kvm of the wrong API version" => Break(() =>
            {
                // A file the service may open read-write, in its own group, whose KVM_GET_API_VERSION fails: not KVM. The same file
                // under a gid the service was not given is the other sentence, so the group check is not what fails here.
                kit.RealKvm = true;
                KvmProbe.Check(kit.Settings.KvmGid + 1, kit.Device).ShouldBe(KvmProbe.WrongGroup(HostStat.Of(kit.Device)!.Value.Gid), "control: the group check tells the files apart");
            }, KvmProbe.Unusable),
            "a /dev/kvm of group 0" => Break(() => (kit.RealKvm, kit.Device) = (true, "/dev/null"), KvmProbe.WrongGroup(0)),
            "a memory cap of max" => Break(() => Write(Path.Combine(kit.Cgroup, "memory.max"), "max"), ContainerBounds.NoRoom),
            "a memory cap below the machines' total" => Break(() => Write(Path.Combine(kit.Cgroup, "memory.max"),
                ((1024L + 511) * 1024 * 1024).ToString(CultureInfo.InvariantCulture)), ContainerBounds.NoRoom),
            "no total memory set" => Break(() => kit.Settings.TotalMemoryMb = 0, ContainerBounds.NoRoom),
            "swap allowed" => Break(() => Write(Path.Combine(kit.Cgroup, "memory.swap.max"), "max"), ContainerBounds.NoRoom),
            "a wrong cloud-hypervisor checksum" => Break(() => Write(Path.Combine(kit.Bin, "cloud-hypervisor"), Sleeper + "# changed\n", Private), MicroVmDoctor.WrongFile("cloud-hypervisor")),
            "a wrong kernel checksum" => Break(() => Write(Path.Combine(kit.Bin, "vmlinux"), "another kernel"), MicroVmDoctor.WrongFile("vmlinux")),
            "no versions.env" => Break(() => File.Delete(Path.Combine(kit.Bin, "versions.env")), MicroVmDoctor.NoPins),
            "no root image" => Break(() => File.Delete(Path.Combine(kit.Shared, "root.img")), MicroVmDoctor.NoRootImage),
            "an old guest protocol" => Break(() => Write(Path.Combine(kit.Shared, "root.json"), RootJson(Protocol(GuestWire.Version - 1))), MicroVmDoctor.OldGuest(GuestWire.Version - 1, GuestWire.Version)),
            "a root.json with no guest protocol" => Break(() => Write(Path.Combine(kit.Shared, "root.json"), RootJson("")), MicroVmDoctor.OldGuest(null, GuestWire.Version)),
            "a reachable engine socket" => Break(() => engine = Listen(kit.EngineSocket), MicroVmDoctor.EngineReachable),
            _ => throw new ArgumentOutOfRangeException(nameof(row)),
        };

        try
        {
            var (problem, launcher) = await CheckAsync(kit, Fake());

            problem.ShouldBe(expected);
            launcher.Spawns.ShouldBeEmpty("a machine was booted before every cheap check had passed");
        }
        finally
        {
            engine?.Dispose();
        }
    }

    /// <summary>
    /// A doctor that cannot look does not pass: an engine folder it cannot list, a folder entry it cannot examine, and a folder whose name has a
    /// space in it (the endpoint's text escapes it) each say the engine's socket is reachable, as the sentence for a socket it saw. The control:
    /// the same kit with an empty folder it can read passes.
    /// </summary>
    [Theory]
    [InlineData("a folder that cannot be listed")]
    [InlineData("an entry that cannot be examined")]
    [InlineData("a socket in a folder with a space in its name")]
    public async Task an_engine_folder_the_doctor_cannot_look_into_is_reachable_not_a_pass(string row)
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "A privileged process can list any folder.");
        var kit = NewKit();
        var engineFolder = Path.GetDirectoryName(kit.EngineSocket)!;
        (await CheckAsync(kit, Fake())).Problem.ShouldBeNull("control: an empty engine folder");
        Socket? engine = null;
        try
        {
            switch (row)
            {
                case "a folder that cannot be listed":
                    File.SetUnixFileMode(engineFolder, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    break;
                case "an entry that cannot be examined":
                    File.WriteAllText(Path.Combine(engineFolder, "something"), "");
                    File.SetUnixFileMode(engineFolder, UnixFileMode.UserRead);
                    break;
                default:
                    var spaced = Path.Combine(Path.GetDirectoryName(engineFolder)!, "my engine");
                    Directory.CreateDirectory(spaced);
                    kit.Settings.Endpoint = "unix://" + Path.Combine(spaced, "podman.sock");
                    engine = Listen(Path.Combine(spaced, "podman.sock"));
                    break;
            }

            var (problem, launcher) = await CheckAsync(kit, Fake());

            problem.ShouldBe(MicroVmDoctor.EngineReachable);
            launcher.Spawns.ShouldBeEmpty("a machine was booted before every cheap check had passed");
        }
        finally
        {
            engine?.Dispose();
            File.SetUnixFileMode(engineFolder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>
    /// The real doctor on a kit whose <c>versions.env</c> the service may not read (an exception its own catches do not name): the doctor lets
    /// it through, and the backend choice turns it into a failed check: <c>auto</c> picks containers with a sentence, <c>microvm</c> refuses to
    /// start with it, and no machine was booted either way.
    /// </summary>
    [Fact]
    public async Task an_unreadable_pins_file_is_a_failed_check_for_the_choice_not_a_crash()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "A privileged process can read any file.");
        var kit = NewKit();
        var pins = Path.Combine(kit.Bin, "versions.env");
        File.SetUnixFileMode(pins, UnixFileMode.None);
        var launcher = new RecordingLauncher(Fake());
        try
        {
            var doctor = new MicroVmDoctor(new Host(kit, launcher));
            await Should.ThrowAsync<UnauthorizedAccessException>(() => doctor.CheckAsync(kit.Settings, TestContext.Current.CancellationToken));

            kit.Settings.Backend = SandboxSettings.BackendAuto;
            var auto = await BackendSelection.ChooseAsync(kit.Settings, doctor.CheckAsync, TestContext.Current.CancellationToken);
            auto.IsMicroVm.ShouldBeFalse();
            auto.Reason.ShouldStartWith("The microVM checks stopped on an unexpected error (UnauthorizedAccessException: ");

            kit.Settings.Backend = SandboxSettings.BackendMicroVm;
            (await Should.ThrowAsync<InvalidOperationException>(() => BackendSelection.ChooseAsync(kit.Settings, doctor.CheckAsync, TestContext.Current.CancellationToken)))
                .Message.ShouldStartWith("The microVM checks stopped on an unexpected error (UnauthorizedAccessException: ");
            launcher.Spawns.ShouldBeEmpty();
        }
        finally
        {
            File.SetUnixFileMode(pins, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>The connect that backs the engine check: it answers for a live socket, and not for a missing path, a stale socket file or a path too long to be one.</summary>
    [Fact]
    public async Task connecting_to_an_engine_socket_is_true_only_for_a_live_one()
    {
        var folder = Path.Combine(Path.GetTempPath(), "msconn-" + Guid.NewGuid().ToString("N")[..10]);
        _folders.Add(folder);
        Directory.CreateDirectory(folder);
        var live = Path.Combine(folder, "live.sock");
        using (var listening = Listen(live))
            (await MicroVmDoctor.CanConnectAsync(live, TestContext.Current.CancellationToken)).ShouldBeTrue("a live socket");

        (await MicroVmDoctor.CanConnectAsync(live, TestContext.Current.CancellationToken)).ShouldBeFalse("a stale socket file with no listener");
        (await MicroVmDoctor.CanConnectAsync(Path.Combine(folder, "missing.sock"), TestContext.Current.CancellationToken)).ShouldBeFalse("a missing path");
        (await MicroVmDoctor.CanConnectAsync(Path.Combine(folder, new string('x', 200)), TestContext.Current.CancellationToken)).ShouldBeFalse("a path too long for a socket");
    }

    private static string Break(Action change, string sentence)
    {
        change();
        return sentence;
    }

    /// <summary>When several checks fail, the first in the plan's order is the answer (folder, KVM, bounds, shared files).</summary>
    [Fact]
    public async Task the_first_failing_check_in_order_is_the_answer()
    {
        var kit = NewKit();
        Write(Path.Combine(kit.Bin, "vmlinux"), "another kernel");
        (await CheckAsync(kit, Fake())).Problem.ShouldBe(MicroVmDoctor.WrongFile("vmlinux"), "control: the shared files fail alone");

        Write(Path.Combine(kit.Cgroup, "memory.max"), "max");
        (await CheckAsync(kit, Fake())).Problem.ShouldBe(ContainerBounds.NoRoom, "bounds come before the shared files");

        (kit.RealKvm, kit.Device) = (true, kit.Device + "-missing");
        (await CheckAsync(kit, Fake())).Problem.ShouldBe(KvmProbe.Unusable, "KVM comes before the bounds");

        File.SetUnixFileMode(kit.Vm, (UnixFileMode)Convert.ToInt32("755", 8));
        (await CheckAsync(kit, Fake())).Problem.ShouldBe(MicroVmDoctor.NotPrivate(kit.Vm), "the folder comes before KVM");
    }

    // ---- the probe boot ---------------------------------------------------------------------------------------------

    /// <summary>A probe machine that ends before its guest answers is a failed check, not a hang.</summary>
    [Fact]
    public async Task a_probe_that_ends_before_the_guest_answers_fails_its_check()
    {
        var kit = NewKit();

        var (problem, launcher) = await CheckAsync(kit, Fake(vmm => vmm.PowerOff()));

        problem.ShouldBe(MicroVmDoctor.ProbeFailed("it ended before the guest answered"));
        launcher.Spawns.ShouldHaveSingleItem();
    }

    /// <summary>
    /// A VMM that never answers (a stand-in cloud-hypervisor that sleeps) is bounded: the check is done within 15 s, the VMM was killed and
    /// reaped (its pid is gone from /proc), and the probe's folder is removed. Run here with a 1 s limit; the default is pinned below.
    /// </summary>
    [Fact]
    public async Task a_hanging_probe_is_bounded()
    {
        MicroVmDoctor.ProbeSeconds.ShouldBeInRange(1, 15, "the shipped bound is over 15 s");
        var kit = NewKit();
        var clock = Stopwatch.StartNew();

        var (problem, launcher) = await CheckAsync(kit, new VmmLauncher(), TimeSpan.FromSeconds(1)).WaitAsync(TimeSpan.FromSeconds(15));

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15));
        problem.ShouldBe(MicroVmDoctor.ProbeFailed("the guest did not answer within 1 s"));
        var (spec, vmm) = launcher.Spawns.ShouldHaveSingleItem();
        Directory.Exists($"/proc/{vmm.Pid}").ShouldBeFalse("the probe's VMM is still a process: it was not killed and reaped");
        vmm.Exited.IsCompleted.ShouldBeTrue();
        Directory.Exists(spec.Folders.Root).ShouldBeFalse("the probe's machine folder was left behind");
    }

    /// <summary>
    /// The probe has no serial and no console (its marker is the agent's Hello, never a line of text) and boots as the probe profile
    /// with no layer; and a Hello whose protocol differs from <c>root.json</c>'s fails the check, with both numbers.
    /// </summary>
    [Fact]
    public async Task the_probe_has_no_serial_and_checks_the_protocol()
    {
        var kit = NewKit();
        var (agreeing, launcher) = await CheckAsync(kit, Fake());
        agreeing.ShouldBeNull("control: an agent of root.json's protocol passes");
        var spec = launcher.Spawns.ShouldHaveSingleItem().Spec;
        var argv = VmmArgv.For(spec);
        argv[argv.ToList().IndexOf("--serial") + 1].ShouldBe("off");
        argv[argv.ToList().IndexOf("--console") + 1].ShouldBe("off");
        VmmArgv.KernelCommandLine(spec).ShouldContain("meshstead.profile=probe");
        VmmArgv.KernelCommandLine(spec).ShouldNotContain("console=");

        var (differing, _) = await CheckAsync(NewKit(), Fake(vmm => vmm.Protocol = GuestWire.Version + 1));
        differing.ShouldBe(MicroVmDoctor.ProbeProtocol(GuestWire.Version + 1, GuestWire.Version));
    }

    private static Socket Listen(string path)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(path));
        socket.Listen(1);
        return socket;
    }
}
