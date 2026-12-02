using System.Collections.Concurrent;
using System.Text;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.MicroVm;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>A launcher that records every spawn (its spec and its VMM) and passes it on.</summary>
internal sealed class RecordingLauncher(IVmmLauncher inner) : IVmmLauncher
{
    private readonly ConcurrentQueue<(VmmSpec Spec, IVmm Vmm)> _spawns = new();

    public IReadOnlyList<(VmmSpec Spec, IVmm Vmm)> Spawns => [.. _spawns];

    public IVmm Spawn(VmmSpec spec)
    {
        var vmm = inner.Spawn(spec);
        _spawns.Enqueue((spec, vmm));
        return vmm;
    }
}

/// <summary>
/// The test's own computer checks: KVM as given (the real probe in the KVM rows), bounds that fit (a test host has no container cap), and
/// the free space a row gives (the real one otherwise).
/// </summary>
internal sealed class TestMicroVmHost(IVmmLauncher launcher, Func<SandboxSettings, string?>? kvm = null, BoundsReport? bounds = null,
    Func<string, long>? freeBytes = null) : IMicroVmHost
{
    public string? KvmProblem(SandboxSettings settings) => kvm?.Invoke(settings);
    public BoundsReport Bounds(SandboxSettings settings) => bounds ?? new BoundsReport(null, []);
    public IVmmLauncher Launcher { get; } = launcher;
    public long FreeBytes(string path) => freeBytes?.Invoke(path) ?? new DriveInfo(path).AvailableFreeSpace;
}

/// <summary>Every line the service logged, formatted (the rows read what a log says, and that it says nothing a guest wrote).</summary>
internal sealed class LogLines : ILogger<MicroVmSandboxRunner>
{
    private readonly ConcurrentQueue<(LogLevel Level, string Text)> _lines = new();

    public IReadOnlyList<(LogLevel Level, string Text)> Lines => [.. _lines];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        _lines.Enqueue((logLevel, formatter(state, exception)));
}

/// <summary>
/// The sandbox service's own pieces on the microVM backend, as the host makes them (<see cref="MicroVmSandboxRunner"/>, its
/// <see cref="EgressSockets"/> over <see cref="VmEgressPlacement"/>, its workspace machines and checkpoints), with the launcher and the
/// clock a row gives. Each rig has a prefix of its own, so one rig's start pass never touches another's machines. It holds the host to
/// the seam's contract as the decision rows' recording backend does (<see cref="Audit"/>).
/// </summary>
internal sealed class VmRig : IAsyncDisposable
{
    private readonly bool _ownFolder;

    /// <summary>
    /// Whether the rig deletes its prefix's machine folders at its end (a KVM rig's live in the kit's shared VM folder). False for the
    /// first host of a row whose second host takes its machines over.
    /// </summary>
    public bool CleanUp { get; private set; }

    private VmRig(SandboxSettings settings, MicroVmSandboxRunner runner, EgressSockets egress, RecordingLauncher launcher, LogLines log, bool ownFolder)
    {
        Settings = settings;
        Runner = runner;
        Egress = egress;
        Launcher = launcher;
        Log = log;
        _ownFolder = ownFolder;
    }

    public SandboxSettings Settings { get; }
    public MicroVmSandboxRunner Runner { get; }
    public EgressSockets Egress { get; }
    public RecordingLauncher Launcher { get; }
    public LogLines Log { get; }
    public WorkspaceMachines Machines => Runner.Machines;
    public MicroVmBackend Backend => Runner.Backend;
    public string VmDirectory => Settings.VmFolder;

    public MachineFolders Folders(string key) => MachineFolders.For(VmDirectory, Settings.Prefix, key);

    /// <summary>A new prefix: a rig's machines are its own.</summary>
    public static string NewPrefix() => "mstest-" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>
    /// A rig on stand-in VMMs (<see cref="FakeLauncher"/>): an egress folder of its own under /tmp, its VM folder inside it with a
    /// root.json (the image id and PATH are a test's), and small disks.
    /// </summary>
    public static async Task<VmRig> FakeAsync(FakeLauncher fake, TimeProvider time, IRunnerDelays? delays = null, string? egressFolder = null,
        string? prefix = null, Action<SandboxSettings>? change = null, BackendChoice? choice = null, Func<string, long>? freeBytes = null)
    {
        var egress = egressFolder ?? SandboxEgressArgs.NewFolder();
        var settings = NewSettings(egress, Path.Join(egress, "vm"), prefix ?? NewPrefix());
        change?.Invoke(settings);
        WriteRootJson(settings.VmFolder, FakeImageId);
        return await StartAsync(settings, new RecordingLauncher(fake), time, delays, kvm: null, ownFolder: egressFolder is null, choice, freeBytes);
    }

    /// <summary>
    /// A rig on real microVMs: the kit's VM folder (its shared root image, kernel and VMM), an egress folder above it, the product's
    /// launcher, the system clock, and the real KVM probe with the account's kvm group.
    /// </summary>
    public static async Task<VmRig> KvmAsync(KvmFixture kvm, IRunnerDelays? delays = null, string? prefix = null, Action<SandboxSettings>? change = null,
        string? vmDirectory = null, bool cleanUp = true, ILogger<EgressSockets>? egressLog = null)
    {
        var vm = vmDirectory ?? kvm.VmDirectory;
        var settings = NewSettings(Path.GetDirectoryName(vm)!, vm, prefix ?? NewPrefix());
        settings.MemoryMb = 1024;
        settings.KvmGid = KvmGid();
        change?.Invoke(settings);
        var rig = await StartAsync(settings, new RecordingLauncher(new VmmLauncher()), TimeProvider.System, delays, s => KvmProbe.Check(s.KvmGid), ownFolder: false,
            egressLog: egressLog);
        rig.CleanUp = cleanUp;
        return rig;
    }

    /// <summary>The group that owns /dev/kvm here (the account is in it), as setup.sh gives it to the service.</summary>
    public static int KvmGid()
    {
        var run = Run.Async("/usr/bin/stat", ["-c", "%g", "/dev/kvm"], TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        return int.Parse(run.Stdout.Trim(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static SandboxSettings NewSettings(string egress, string vm, string prefix) => new()
    {
        Token = new string('t', SandboxSettings.MinTokenLength),
        Backend = SandboxSettings.BackendMicroVm,
        EgressDirectory = egress,
        EgressToken = SandboxEgressArgs.Token,
        EgressCore = "127.0.0.1:9",
        VmDirectory = vm,
        Prefix = prefix,
        MemoryMb = 512,
        Cpus = 1,
        WorkspaceDiskGb = 1,
        LayerDiskGb = 1,
        TotalMemoryMb = 0,
    };

    public const string FakeImageId = "1111111111111111111111111111111111111111111111111111111111111111";
    public const string FakePath = "PATH=/usr/local/bin:/usr/bin:/bin";

    /// <summary>A root.json as build-root.sh writes it (the tests' own image id).</summary>
    public static void WriteRootJson(string vmDirectory, string imageId, string path = FakePath)
    {
        var shared = MachineFolders.Shared(vmDirectory);
        Directory.CreateDirectory(shared);
        File.WriteAllText(Path.Combine(shared, "root.json"),
            $$"""{"imageId":"{{imageId}}","labels":{"meshstead.guest":"1","meshstead.guest-root":"1","meshstead.system-paths":"root","meshstead.containers":"1"},"env":["{{path}}"]}""" + "\n");
    }

    private static async Task<VmRig> StartAsync(SandboxSettings settings, RecordingLauncher launcher, TimeProvider time, IRunnerDelays? delays,
        Func<SandboxSettings, string?>? kvm, bool ownFolder, BackendChoice? choice = null, Func<string, long>? freeBytes = null,
        ILogger<EgressSockets>? egressLog = null)
    {
        MicroVmSettings.Problems(settings).ShouldBeEmpty("the rig's settings");
        var options = Options.Create(settings);
        var egress = new EgressSockets(options, new VmEgressPlacement(settings), TimeProvider.System, egressLog ?? NullLogger<EgressSockets>.Instance);
        await egress.StartAsync(CancellationToken.None);
        var log = new LogLines();
        var runner = new MicroVmSandboxRunner(options, egress, delays ?? new NoRunnerDelays(), time, new TestMicroVmHost(launcher, kvm, freeBytes: freeBytes), log, choice);
        await runner.StartAsync(CancellationToken.None);
        return new VmRig(settings, runner, egress, launcher, log, ownFolder);
    }

    /// <summary>The service's start pass (the idle reaper's first step), as a new host runs it.</summary>
    public Task StartPassAsync() => Machines.ReapOrphansAsync(CancellationToken.None);

    /// <summary>
    /// The contract breaches the host stands on: a VMM that runs while the host holds no memory for its key (Create and Start must throw
    /// only once their machine is confirmed not running).
    /// </summary>
    public string[] Audit()
    {
        var reserved = Machines.Admission.Keys().Select(k => MachineFolders.Id16Of(Settings.Prefix, k)).ToHashSet(StringComparer.Ordinal);
        return [.. Launcher.Spawns.Where(s => !s.Vmm.Exited.IsCompleted && !reserved.Contains(s.Spec.Folders.Id16))
            .Select(s => $"{s.Spec.Folders.Id16} runs with no memory reserved")];
    }

    /// <summary>A command through the runner, as the API runs it.</summary>
    public Task<RunResult> RunAsync(string key, string command, int seconds = 60, string? stdin = null, CancellationToken ct = default) =>
        Runner.RunAsync(new RunSpec(key, ["bash", "--noprofile", "--norc", "-c", command], stdin, TimeSpan.FromSeconds(seconds), 1_000_000, null), ct);

    /// <summary>A shell script as root in the machine started last, as the host itself reaches a guest: its stdout.</summary>
    public async Task<string> RootAsync(string script)
    {
        var (spec, vmm) = Launcher.Spawns[^1];
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var pending = await GuestClient.PrepareExecAsync(spec.Folders.VsockSocket, vmm.Secret, ExecUser.Root, ["/bin/sh", "-c", script], AgentMachine.Env, deadline.Token);
        await using var session = await pending.StartAsync(deadline.Token);
        try { await session.CloseStdinAsync(deadline.Token); } catch (IOException) { }
        var stdout = new MemoryStream();
        var buffer = new byte[65536];
        while (true)
        {
            var read = await session.ReadAsync(buffer, deadline.Token);
            if (read.Stream == ExecStream.End) break;
            if (read.Stream == ExecStream.Stdout) stdout.Write(buffer, 0, read.Count);
        }
        await session.ExitCodeAsync(deadline.Token);
        return System.Text.Encoding.UTF8.GetString(stdout.ToArray());
    }

    public async ValueTask DisposeAsync()
    {
        await Runner.StopAsync(CancellationToken.None);
        await Egress.DisposeAsync();
        if (_ownFolder && Directory.Exists(Settings.EgressDirectory)) Directory.Delete(Settings.EgressDirectory, recursive: true);
        if (!CleanUp) return;
        // This rig's machine folders (its VMMs ended with it): each stored key hashes to its folder's name under this rig's prefix.
        var k = Path.Combine(VmDirectory, "k");
        foreach (var folder in Directory.Exists(k) ? Directory.EnumerateDirectories(k) : [])
        {
            var key = Path.Combine(folder, "host", "key");
            if (File.Exists(key) && WorkspaceKey.IsValid(File.ReadAllText(key))
                && MachineFolders.Id16Of(Settings.Prefix, File.ReadAllText(key)) == Path.GetFileName(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A key of the kind, new.</summary>
    public static string NewKey(MachineKind kind) => kind switch
    {
        MachineKind.Person => WorkspaceKey.ForPerson(Guid.NewGuid(), "agent"),
        MachineKind.Room => WorkspaceKey.ForRoom(Guid.NewGuid(), "agent"),
        _ => WorkspaceKey.ForScratch(Guid.NewGuid()),
    };
}

/// <summary>A delay seam whose Hello hold, while armed, waits until it is let go (and holds only the boots that start meanwhile).</summary>
internal sealed class HelloHold : IRunnerDelays
{
    private volatile TaskCompletionSource? _hold;

    public Task BeforeContainerReadyAsync() => Task.CompletedTask;
    public Task BeforeSnapshotAsync() => Task.CompletedTask;

    public Task BeforeHelloAsync() => _hold?.Task ?? Task.CompletedTask;

    public void Arm() => _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Release()
    {
        var hold = _hold;
        _hold = null;
        hold?.TrySetResult();
    }
}

/// <summary>A delay seam whose end-logging hold, while armed, waits until it is let go: a VMM's end is logged after the machine has a new VMM.</summary>
internal sealed class EndLoggedHold : IRunnerDelays
{
    private volatile TaskCompletionSource? _hold;

    public Task BeforeContainerReadyAsync() => Task.CompletedTask;
    public Task BeforeSnapshotAsync() => Task.CompletedTask;

    public Task BeforeEndLoggedAsync() => _hold?.Task ?? Task.CompletedTask;

    public void Arm() => _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Release()
    {
        var hold = _hold;
        _hold = null;
        hold?.TrySetResult();
    }
}
