using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Meshstead.GuestProtocol;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Logging;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>
/// The machine lifecycle on microVMs (the plan's sections 3 and 5): one cloud-hypervisor per running machine, a direct child of the sandbox service
/// (<see cref="IVmmLauncher"/>, <see cref="VmmProcess"/> in the product), booted from the shared read-only root with the key's own
/// workspace image and (for a person's or a room's machine) its own writable layer, and driven only through its guest agent with the
/// boot's secret. It decides nothing: the host holds the key locks, admission, the idle policy and the start pass, and calls this in
/// the order it needs.
/// <para>
/// A machine is its folder (<see cref="MachineFolders"/>, named by a hash of the prefix and the key) with a record
/// (<see cref="MachineRecord"/>, written once its first boot answered) and, while it runs, its VMM in this backend's table. Running
/// means a VMM spawned here that is not yet reaped; a machine with a record and no such VMM is stopped (after the service's own
/// restart every kept machine is). The id the host holds is the folder's name, so an exec maps it to the key's machine here.
/// </para>
/// <para>
/// Every VMM's end has a cause: asked for by the backend (a stop, a removal, a failed start, the service's end), or not (it exited by
/// itself, or something killed it), which is logged in one line with its exit status or signal and never anything the guest wrote. A
/// command in flight then ends lost, and the key's next command boots the machine again. A kill whose reap does not come within its
/// bound leaves the machine stuck: it still counts as running (its memory stays reserved), no second VMM is ever spawned for its key,
/// and the stop or removal that asked says it could not confirm it.
/// </para>
/// </summary>
internal sealed class MicroVmBackend : IMachineBackend, ITcpTunnelBackend, IMachineHold, IAsyncDisposable
{
    /// <summary>
    /// How long a stop or a removal waits for the machine's gate (a boot or another stop that holds it), as the container backend's
    /// bound: past it the call says it could not confirm. A stop that gets the gate then has <see cref="SleepGrace"/> for the guest and
    /// <see cref="ReapWait"/> for the reap, so one call takes up to 20 s when the gate is contended (the host holds the key's lock
    /// through every lifecycle call, so it is not, in practice).
    /// </summary>
    public static readonly TimeSpan RemoveTimeout = TimeSpan.FromSeconds(10);
    /// <summary>How long a VMM has from guest-sleep's start to its exit before it is killed.</summary>
    public static readonly TimeSpan SleepGrace = TimeSpan.FromSeconds(5);
    /// <summary>How long a killed VMM has to be reaped before its machine is called stuck.</summary>
    public static readonly TimeSpan ReapWait = TimeSpan.FromSeconds(5);
    /// <summary>How long a booting guest has to answer the first Hello (a boot takes well under a second).</summary>
    public static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(5);
    /// <summary>How long a guest has to freeze its workspace for a copy (<c>sync -f</c>, then <c>fsfreeze -f</c>), and again to thaw it.</summary>
    public static readonly TimeSpan FreezeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The guest's freeze program (util-linux), run as root from the lower.</summary>
    public const string Fsfreeze = "/usr/sbin/fsfreeze";
    /// <summary>The guest's sync (coreutils), run as root from the lower.</summary>
    public const string Sync = "/usr/bin/sync";

    /// <summary>The commands' cgroup's memory events, as a process in the guest sees them (guest-init makes <c>work</c>).</summary>
    public const string MemoryEvents = "/sys/fs/cgroup/work/memory.events";

    public const string TakenOver = "This machine was stopped because its guest agent was taken over; an administrator must look at the log.";
    public const string Unmountable = "This workspace's disk could not be mounted; restore an undo point or delete the workspace.";
    public const string NoAnswer = "The workspace's machine did not answer as it started, so nothing was run in it.";
    public const string EndedAsItStarted = "The workspace's machine ended as it started.";
    public const string AlreadyRunning = "The workspace's machine is running already; no second one is started for it.";
    public const string Stopping = "The sandbox is stopping, so no machine is started.";

    /// <summary>The status's warning for a quarantined key: whose it is, and the file whose removal lets it start again.</summary>
    public static string QuarantinedWarning(string key, string marker) =>
        $"The machine for {key} is quarantined because its guest agent was taken over. Look at the sandbox's log, then remove {marker} to let it start again with a fresh layer.";

    private const long MiB = 1024 * 1024;

    private readonly SandboxSettings _settings;
    private readonly string _vm;
    private readonly IVmmLauncher _launcher;
    private readonly IRunnerDelays _delays;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly VmWorkspaceStore _store;
    private readonly VmEgressPlacement _egress;
    /// <summary>One entry per machine folder this backend has touched, by its name (the host's machine id).</summary>
    private readonly ConcurrentDictionary<string, Vm> _machines = new(StringComparer.Ordinal);
    /// <summary>
    /// Machine folders quarantined whose <c>host/compromised</c> could not be written (a full disk, say): refused in memory instead, until
    /// the service restarts. Every other quarantine is the file alone (<see cref="MachineQuarantine"/>).
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _unsaved = new(StringComparer.Ordinal);
    /// <summary>
    /// Held while a VMM is spawned and entered in its machine's entry, and while the service's end takes its snapshot of them: so
    /// every VMM is either in that snapshot or never spawned (<see cref="_closed"/>).
    /// </summary>
    private readonly Lock _spawning = new();
    private bool _closed;

    /// <param name="freeBytes">The bytes free on the file system that holds a path (<see cref="IMicroVmHost.FreeBytes"/>): the undo points' floor.</param>
    public MicroVmBackend(SandboxSettings settings, IVmmLauncher launcher, IRunnerDelays delays, TimeProvider time, ILogger log, Func<string, long> freeBytes)
    {
        _settings = settings;
        _vm = Path.GetFullPath(settings.VmFolder);
        _launcher = launcher;
        _delays = delays;
        _time = time;
        _log = log;
        _store = new VmWorkspaceStore(settings, _vm, this, delays, time, freeBytes, log);
        Backups = new WorkspaceBackups(settings, _store, _vm, time, freeBytes, WorkspaceBackups.ZstdAsync, log);
        _egress = new VmEgressPlacement(settings);
    }

    public string Name => "microvm";

    /// <summary>The nightly workspace backups (T13); run by the sandbox's backup scheduler.</summary>
    public WorkspaceBackups Backups { get; }

    public string MemoryEventsPath => MemoryEvents;

    /// <summary>A machine that booted and whose VMM then ended keeps its layer (the plan's rule: only a VMM that exits before its guest answers, or a second time-out in a row, replaces one); <see cref="StartAsync"/> applies it.</summary>
    public bool WakesAHealedMachine => true;

    /// <summary>A machine's guest RAM and the VMM's own overhead.</summary>
    public long ReserveBytes => (_settings.MemoryMb + (long)VmmArgv.VmmOverheadMb) * MiB;

    public IWorkspaceStore Workspaces => _store;

    public IEgressPlacement Egress => _egress;

    /// <summary>
    /// The root image's presence and whether its machines can have containers inside; one warning per quarantined key
    /// (<see cref="QuarantinedWarning"/>); and, below the free-space floor, that no undo point is taken.
    /// </summary>
    public Task<BackendStatus> StatusAsync(CancellationToken ct)
    {
        List<string> warnings = [.. QuarantineWarnings()];
        if (_store.BelowFloor(out var free)) warnings.Add(VmWorkspaceStore.FloorWarning(free));
        warnings.AddRange(Backups.Warnings(_time.GetUtcNow()));
        try
        {
            var root = RootImage.Read(_vm);
            return Task.FromResult(new BackendStatus(true, root.Containers, warnings, root.Compose, Backups.Summary()));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Task.FromResult(new BackendStatus(false, false, warnings));
        }
    }

    private IEnumerable<string> QuarantineWarnings()
    {
        var k = Path.Combine(_vm, "k");
        if (!Directory.Exists(k)) yield break;
        foreach (var folder in Directory.EnumerateDirectories(k))
        {
            var name = Path.GetFileName(folder);
            if (!MachineFolders.IsId16(name)) continue;
            var folders = MachineFolders.ForId(_vm, name);
            if (IsQuarantined(folders) && _store.OwnKey(folders) is { } key) yield return QuarantinedWarning(key, folders.CompromisedFile);
        }
    }

    /// <summary>Whether nothing may be booted in the folder: its <c>host/compromised</c> is there, or could not be written.</summary>
    /// <summary>A quarantined key is refused: nothing is booted for it (<see cref="Refused"/>).</summary>
    public bool Refuses(string key) => IsQuarantined(For(key));

    private bool IsQuarantined(MachineFolders folders) => _unsaved.ContainsKey(folders.Id16) || MachineQuarantine.IsThere(folders);

    public IDecision Begin(bool pass) => new RootOfThisDecision(pass, () => RootImage.Read(_vm), _log);

    /// <summary>The service's start, before anything runs: every workspace copy a crash cut short goes (<see cref="VmWorkspaceStore.SweepUnfinishedCopies"/>).</summary>
    internal void SweepUnfinishedCopies() => _store.SweepUnfinishedCopies();

    private MachineFolders For(string key) => MachineFolders.For(_vm, _settings.Prefix, key);

    private Vm Entry(MachineFolders folders, string key) => _machines.GetOrAdd(folders.Id16, _ => new Vm(folders, key));

    /// <summary>A machine as this backend looked at it, with its record, for a later comparison.</summary>
    private sealed record VmLook(string Id, string? Key, MachineState State, long ReservedBytes, MachineRecord Record)
        : MachineLook(Id, Key, State, null, ReservedBytes);

    /// <summary>
    /// Every machine of this install's: a folder whose stored key hashes to its name under this prefix, with a record or a running VMM.
    /// A folder that is not this install's, or holds a workspace only, is not a machine and is not listed (nothing of it is touched).
    /// </summary>
    public Task<IReadOnlyList<MachineLook>> ListAsync(CancellationToken ct)
    {
        var looks = new List<MachineLook>();
        var k = Path.Combine(_vm, "k");
        if (!Directory.Exists(k)) return Task.FromResult<IReadOnlyList<MachineLook>>(looks);
        foreach (var folder in Directory.EnumerateDirectories(k))
        {
            var name = Path.GetFileName(folder);
            if (!MachineFolders.IsId16(name)) continue;
            var folders = MachineFolders.ForId(_vm, name);
            if (_store.OwnKey(folders) is not { } key) continue;
            var running = IsRunning(name);
            if (!running && !File.Exists(folders.RecordFile)) continue;
            looks.Add(new MachineLook(name, key, running ? MachineState.Running : MachineState.Stopped, null, ReserveBytes));
        }
        return Task.FromResult<IReadOnlyList<MachineLook>>(looks);
    }

    /// <summary>
    /// The key's machine: null when its folder holds no machine. A folder whose stored key is another's is refused
    /// (<see cref="ForeignMachineFolderException"/>). Running while its VMM is (stuck included); otherwise stopped.
    /// </summary>
    public Task<MachineLook?> LookAsync(string key, CancellationToken ct)
    {
        var folders = For(key);
        MachineKeyFile.Check(folders, key);
        var running = IsRunning(folders.Id16);
        var record = MachineRecord.Read(folders) ?? (running ? MachineRecord.Invalid : null);
        if (record is null) return Task.FromResult<MachineLook?>(null);
        return Task.FromResult<MachineLook?>(new VmLook(folders.Id16, key, running ? MachineState.Running : MachineState.Stopped, ReserveBytes, record));
    }

    public Task<MachineLook?> LookAgainAsync(MachineLook listed, CancellationToken ct)
    {
        if (!MachineFolders.IsId16(listed.Id) || _store.OwnKey(MachineFolders.ForId(_vm, listed.Id)) is not { } key) return Task.FromResult<MachineLook?>(null);
        return LookAsync(key, ct);
    }

    /// <summary>
    /// <c>machine record</c> for a record that cannot be read, <c>profile</c> for another kind (a room's machine made with root is another
    /// kind than one made without), and for a kept machine
    /// <c>root image</c> when it was made from another root image than the current one (never <c>containers</c>: a microVM has no such
    /// flag). A pass that cannot read the root image compares the rest only.
    /// </summary>
    public async Task<string?> DifferenceAsync(MachineLook machine, MachineWant want, IDecision decision, CancellationToken ct)
    {
        var record = (machine as VmLook)?.Record ?? throw new ArgumentException("Only a machine this backend looked at can be compared.", nameof(machine));
        if (ReferenceEquals(record, MachineRecord.Invalid)) return "machine record";
        if (record.Kind != MachineRecord.KindName(want.Kind, _settings.RoomRoot)) return "profile";
        if (!want.Kept) return null;
        return await Root(decision).GetAsync(ct) is { } root && root.ImageId != record.ImageId ? "root image" : null;
    }

    /// <summary>
    /// Makes and boots the key's machine: the workspace (its image made when the key has none), a fresh layer for a person's or a
    /// room's, the host's socket (<paramref name="beforeMachine"/>), then the VMM and its first Hello; the record once it answered. A
    /// failure (<paramref name="beforeMachine"/>'s included) ends the VMM (and waits for its reap) and removes the layer it made before
    /// it throws. A quarantined key is refused before anything is made (its layer and record discarded again: <see cref="Refused"/>).
    /// </summary>
    public async Task<string> CreateAsync(MachineWant want, IDecision decision, Func<Task> beforeMachine, CancellationToken ct)
    {
        var folders = For(want.Key);
        var vm = Entry(folders, want.Key);
        await vm.Gate.WaitAsync(ct);
        try
        {
            if (IsQuarantined(folders)) throw Refused(folders);
            var root = await Root(decision).RequiredAsync(ct);
            if (vm.Vmm is { Exited.IsCompleted: false }) throw new InvalidOperationException(AlreadyRunning);
            await _store.EnsureAsync(want.Key, ct);
            if (File.Exists(folders.RecordFile)) throw new InvalidOperationException("The workspace's machine is there already.");
            var layer = HasLayer(want.Kind);
            if (layer)
            {
                // No record, so any layer here is a leftover of a make that never booted: never a machine's.
                File.Delete(folders.LayerImage);
                await MachineFolders.CreateSparseExt4(folders.LayerImage, _settings.LayerDiskGb, 0, ct);
            }
            try
            {
                await beforeMachine();
                var boot = await BootAsync(vm, Spec(folders, want.Kind), root, wake: false, ct);
                try
                {
                    new MachineRecord(root.ImageId, MachineRecord.KindName(want.Kind, _settings.RoomRoot), _time.GetUtcNow()).Write(folders);
                }
                catch
                {
                    await EndAsync(vm, boot);
                    throw;
                }
            }
            catch
            {
                if (layer) DeleteQuietly(folders.LayerImage);
                throw;
            }
            _log.LogInformation("Started the machine for {Workspace}", want.Key);
            return folders.Id16;
        }
        finally
        {
            vm.Gate.Release();
        }
    }

    /// <summary>
    /// After a create that threw: whether the key's VMM is not reaped (a stuck one), so the host keeps its memory. Local state only.
    /// </summary>
    public Task<bool> RunsAfterFailedMakeAsync(string key, CancellationToken ct) => Task.FromResult(IsRunning(For(key).Id16));

    /// <summary>
    /// Boots a kept machine that matches. <see cref="MachineCannotStartException"/> (the host replaces it once) when it has no record or
    /// layer, when its VMM exits before its guest answers, or on a second boot in a row whose guest does not answer in time; any other
    /// failure (a first such time-out, a workspace that cannot be mounted, an older guest, a quarantine) is the command's error, never a
    /// heal.
    /// </summary>
    public async Task StartAsync(string id, MachineWant want, IDecision decision, CancellationToken ct)
    {
        var folders = For(want.Key);
        if (folders.Id16 != id) throw new ArgumentException("That machine is not the key's.", nameof(id));
        var vm = Entry(folders, want.Key);
        await vm.Gate.WaitAsync(ct);
        try
        {
            if (IsQuarantined(folders)) throw Refused(folders);
            var root = await Root(decision).RequiredAsync(ct);
            if (vm.Vmm is { Exited.IsCompleted: false }) throw new InvalidOperationException(AlreadyRunning);
            if (MachineRecord.Read(folders) is null) throw new MachineCannotStartException("The machine has no record.");
            if (HasLayer(want.Kind) && !File.Exists(folders.LayerImage)) throw new MachineCannotStartException("The machine's layer is missing.");
            // The command's error, never a heal: a new machine would get an empty disk in place of the files (only a key with no
            // workspace state at all is given one).
            if (!File.Exists(folders.WorkspaceImage)) throw new InvalidOperationException(VmWorkspaceStore.DiskMissing);
            await BootAsync(vm, Spec(folders, want.Kind), root, wake: true, ct);
        }
        finally
        {
            vm.Gate.Release();
        }
    }

    /// <summary>
    /// Spawns the machine's VMM (its stale socket removed first) and binds its guest with the first Hello, within
    /// <see cref="HelloTimeout"/>. Every failure ends the VMM first (a kill, and its reap waited for within <see cref="ReapWait"/>),
    /// and then throws what it was for the host (see <see cref="StartAsync"/>). A link in the socket folder, or a guest bound by
    /// someone else first, quarantines the machine (<see cref="Quarantine"/>). Under the machine's gate.
    /// </summary>
    private async Task<Boot> BootAsync(Vm vm, VmmSpec spec, RootImage root, bool wake, CancellationToken ct)
    {
        try
        {
            using var sockets = VmSockets.Open(spec.Folders);
            sockets.RemoveStale();
        }
        catch (SockTamperedException e)
        {
            throw Quarantine(vm, e.Message, e);
        }
        IVmm vmm;
        Boot boot;
        lock (_spawning)
        {
            if (_closed) throw new InvalidOperationException(Stopping);
            vmm = _launcher.Spawn(spec);
            boot = vm.Started(vmm, root.PathVariable);
        }
        _ = WatchAsync(vm, boot);
        Exception failure;
        using (var hello = new CancellationTokenSource(HelloTimeout, _time))
        using (var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, hello.Token))
        {
            // A VMM that exits ends the wait for its Hello at once.
            _ = vmm.Exited.ContinueWith(_ =>
            {
                try { bound.Cancel(); } catch (ObjectDisposedException) { }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            try
            {
                await _delays.BeforeHelloAsync().WaitAsync(bound.Token);
                var answer = await GuestClient.HelloAsync(t => ConnectAgentAsync(spec.Folders, t), vmm.Secret, bound.Token);
                // The guest has read its secret (its agent answered with it): the disk it came on goes from the host now, not at the
                // VMM's end. The VMM keeps the file open; nothing can open it by name again.
                if (answer is HelloResult.Bound) File.Delete(spec.Folders.BootSecretImage);
                if (answer is HelloResult.Bound { Hello: var said } && said.Protocol == GuestWire.Version && said.Workspace == WorkspaceState.Ok)
                {
                    vm.HelloFailures = 0;
                    return boot;
                }
                failure = answer switch
                {
                    // Never a heal: a new layer would not change what the guest speaks, or make its workspace disk mountable.
                    HelloResult.Bound { Hello.Protocol: not GuestWire.Version } => new InvalidOperationException(RootImage.Outdated),
                    HelloResult.Bound => new InvalidOperationException(Unmountable),
                    _ => Quarantine(vm, "its guest agent was taken over (something else had its boot secret)", new GuestAlreadyBoundException()),
                };
            }
            catch (SockTamperedException e)
            {
                failure = Quarantine(vm, e.Message, e);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await EndAsync(vm, boot);
                throw;
            }
            catch (Exception e)
            {
                // A VMM that just died may not be reaped yet when its connection breaks: a moment for the reap.
                if (e is not OperationCanceledException) await Task.WhenAny(vmm.Exited, Task.Delay(TimeSpan.FromMilliseconds(200), CancellationToken.None));
                if (vmm.Exited.IsCompleted && !boot.Requested)
                {
                    // It exited by itself before its guest answered (the watch logs how): a guest that cannot boot. Replaced once.
                    vm.HelloFailures = 0;
                    failure = new MachineCannotStartException(EndedAsItStarted, e);
                }
                else if (e is OperationCanceledException)
                {
                    // Alive, and no answer in time: the layer stays. Only a second time in a row is a machine that cannot start (F16).
                    vm.HelloFailures++;
                    _log.LogWarning("The machine for {Workspace} did not answer within {Seconds} s as it started", vm.Key, HelloTimeout.TotalSeconds);
                    if (wake && vm.HelloFailures >= 2)
                    {
                        vm.HelloFailures = 0;
                        failure = new MachineCannotStartException(NoAnswer);
                    }
                    else failure = new TimeoutException(NoAnswer);
                }
                else failure = e;
            }
        }
        await EndAsync(vm, boot);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        throw failure;
    }

    /// <summary>
    /// The machine's VMM or its folder was compromised (the plan's takeover quarantine): its guest agent answered the launcher's Hello as
    /// bound already (something other than this service had the boot's secret), or its socket folder held a link. <c>host/compromised</c>
    /// is written first (in memory instead when it cannot be), so nothing is booted for the key from here on, after a restart too; then
    /// its layer goes (a guest that was taken over wrote it), its record with it, and one loud line says so. The workspace stays. The
    /// caller ends the VMM. The command gets <see cref="TakenOver"/>, never a heal. The discards are repeated at every refusal
    /// (<see cref="Refused"/>), so a crash between the marker and them cannot let the old layer boot once the marker is removed.
    /// </summary>
    private InvalidOperationException Quarantine(Vm vm, string why, Exception cause)
    {
        var folders = vm.Folders;
        try
        {
            MachineQuarantine.Write(folders, _time.GetUtcNow(), why);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _unsaved[folders.Id16] = 0;
            _log.LogError("Could not write {Marker} ({ExceptionType}): the machine for {Workspace} is refused only until the sandbox restarts", folders.CompromisedFile, e.GetType().Name, vm.Key);
        }
        DiscardMachine(folders);
        _log.LogError("The machine for {Workspace} was quarantined: {Why}. It was stopped and its layer discarded; it is not started again until {Marker} is removed", vm.Key, why, folders.CompromisedFile);
        return new InvalidOperationException(TakenOver, cause);
    }

    /// <summary>
    /// A quarantined key is refused: its layer and record are discarded again first (under the key's gate, so a released key's new
    /// machine is never in the way). The first discard, <see cref="Quarantine"/>'s, can have been cut short (a crash after the marker was
    /// written, an unlink that failed): without this the old layer would boot again the moment the administrator removes the marker.
    /// </summary>
    private InvalidOperationException Refused(MachineFolders folders)
    {
        DiscardMachine(folders);
        return new InvalidOperationException(TakenOver);
    }

    /// <summary>
    /// Removes the machine's layer (and what a layer's make left, <c>.partial</c>) and its record. Idempotent: a file that is not there
    /// is not an error, and a failure is left for the next refusal. <c>unlink</c> never follows a link in the last name, and the folders
    /// are the service's own, which no VMM can write.
    /// </summary>
    private static void DiscardMachine(MachineFolders folders)
    {
        DeleteQuietly(folders.LayerImage);
        DeleteQuietly(folders.LayerImage + ".partial");
        DeleteQuietly(folders.RecordFile);
    }

    /// <summary>
    /// Stops the machine: guest-sleep as root from the lower (trim, sync, a clean remount, power off), the VMM's exit within
    /// <see cref="SleepGrace"/>, else a kill; true once the reap confirms it, within the backend's own bound. A machine with no VMM
    /// running is stopped already.
    /// </summary>
    public async Task<bool> StopConfirmedAsync(string id, string key)
    {
        if (!_machines.TryGetValue(id, out var vm) || vm.Current is not { Vmm.Exited.IsCompleted: false } boot) return true;
        if (!await vm.Gate.WaitAsync(RemoveTimeout)) return false;
        try
        {
            if (!ReferenceEquals(vm.Current, boot) || boot.Vmm.Exited.IsCompleted) return true;
            var vmm = boot.Vmm;
            boot.Requested = true;
            var start = _time.GetTimestamp();
            using (var grace = new CancellationTokenSource(SleepGrace, _time))
            {
                try
                {
                    await using var pending = await PrepareAsync(vm, vmm, ExecUser.Root, LowerHeads.Script(LowerHeads.GuestSleep), [], "/", ExecKind.Service, grace.Token, ended: true);
                    await using var session = await pending.StartAsync(grace.Token);
                    await DrainAsync(session, grace.Token);
                }
                catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or GuestProtocolException or MachineExecRefusedException)
                {
                    // The power-off ends the connection under it; a guest that never answers is killed below.
                }
            }
            var left = SleepGrace - _time.GetElapsedTime(start);
            if (await ExitedWithinAsync(vmm, left > TimeSpan.Zero ? left : TimeSpan.Zero)) return Reaped(vmm);
            return await EndAsync(vm, boot);
        }
        finally
        {
            vm.Gate.Release();
        }
    }

    /// <summary>A kill takes what the guest has not written out yet with it, so the machine is put to sleep first (<see cref="StopConfirmedAsync"/>).</summary>
    public Task FlushAsync(string id, string key) => StopConfirmedAsync(id, key);

    /// <summary>
    /// Removes the machine and its layer, never its workspace: a running VMM is killed (and its reap waited for within
    /// <see cref="ReapWait"/>), then its layer and its record are deleted. False when its VMM is not reaped in time (stuck). Asked
    /// without a key, only a folder that stores a key of this install's is touched.
    /// </summary>
    public async Task<bool> RemoveAsync(string id, string? key)
    {
        if (!MachineFolders.IsId16(id)) return true;
        var folders = MachineFolders.ForId(_vm, id);
        if (key is not null && MachineFolders.Id16Of(_settings.Prefix, key) != id) throw new ArgumentException("That machine is not the key's.", nameof(id));
        // Without a key the folder's own says whose it is: another install's, or one with no readable key, is nothing of this backend's to delete.
        if (key is null && _store.OwnKey(folders) is null) return true;
        var vm = _machines.GetValueOrDefault(id);
        if (vm is not null)
        {
            if (!await vm.Gate.WaitAsync(RemoveTimeout)) return false;
            try
            {
                if (vm.Current is { Vmm.Exited.IsCompleted: false } boot && !await EndAsync(vm, boot)) return false;
                DeleteMachine(folders);
            }
            finally
            {
                vm.Gate.Release();
            }
        }
        else DeleteMachine(folders);
        return true;
    }

    /// <summary>What makes the machine, beside its workspace: its layer and its record (and a boot secret a crash may have left).</summary>
    private static void DeleteMachine(MachineFolders folders)
    {
        File.Delete(folders.LayerImage + ".partial");
        File.Delete(folders.LayerImage);
        File.Delete(folders.RecordFile);
        File.Delete(folders.BootSecretImage);
    }

    /// <summary>
    /// Phase one of an exec: a connection to the machine's agent, its <c>CONNECT</c> and the boot's secret, under the budget. The agent's
    /// commands get the profile's variables with the root image's <c>PATH</c>, in the workspace; <paramref name="extraEnvironment"/>,
    /// when given, is appended after them on this one exec when it is the request's own command (a run's fixed Git-transport
    /// entries), never on a service exec; and a root exec runs its program
    /// from the guest's read-only lower through the lower's loader (<see cref="LowerHeads"/>), in <c>/</c>, with nothing in its
    /// environment, as before. A machine with no VMM running, or one whose VMM is gone by the time the connection fails, refuses it
    /// (<see cref="MachineExecRefusedException"/>, with the cause); so does a quarantined one (a VMM stuck after its quarantine still
    /// runs: nothing is sent to it).
    /// </summary>
    public Task<IPendingExec> PrepareExecAsync(string id, ExecUser user, IReadOnlyList<string> argv, ExecKind kind, CancellationToken budget,
        IReadOnlyList<string>? extraEnvironment)
    {
        if (!_machines.TryGetValue(id, out var vm) || vm.Vmm is not { Exited.IsCompleted: false } vmm)
            throw new MachineExecRefusedException("The machine is not running.", new IOException("The workspace's machine is not running."));
        // The extra environment is a command's alone, as in the container backend's Env: a service exec (the memory read,
        // the group killer) and a root exec run with none of it, whatever a caller passes - today's runner passes null for
        // both, and this keeps a direct caller's extras from leaking into the service's execs.
        return user == ExecUser.Root
            ? PrepareAsync(vm, vmm, ExecUser.Root, LowerHeads.ForRoot(argv), [], "/", kind, budget)
            : PrepareAsync(vm, vmm, ExecUser.Agent, argv,
                MachineProfile.Variables(MachineProfile.KindOf(vm.Key), vm.PathVariable, HasRoot(MachineProfile.KindOf(vm.Key)))
                    .Concat(kind == ExecKind.Command ? extraEnvironment ?? [] : []).ToList(),
                MachineProfile.WorkspacePath, kind, budget);
    }

    /// <summary>
    /// One connection to the machine's agent. A quarantined machine is refused first (its VMM may be stuck, still running: nothing is
    /// sent to it, whoever asks). A link in its socket folder quarantines it there and then: its VMM is ended (unless the
    /// caller, a stop, ends it itself: <paramref name="ended"/>) and the exec is refused with <see cref="TakenOver"/> as its cause.
    /// </summary>
    private async Task<IPendingExec> PrepareAsync(Vm vm, IVmm vmm, ExecUser user, IReadOnlyList<string> argv, IReadOnlyList<string> env,
        string cwd, ExecKind kind, CancellationToken budget, bool ended = false)
    {
        // The one place every exec passes, the service's own (guest-sleep, guest-busy) included: nothing is sent to a quarantined machine.
        if (IsQuarantined(vm.Folders))
            throw new MachineExecRefusedException("The machine was taken over.", new InvalidOperationException(TakenOver));
        try
        {
            return new VmPendingExec(await GuestClient.PrepareExecAsync(t => ConnectAgentAsync(vm.Folders, t), vmm.Secret, user, argv, env, budget, cwd), kind);
        }
        catch (SockTamperedException e)
        {
            var failure = Quarantine(vm, e.Message, e);
            if (!ended && vm.Current is { } boot && ReferenceEquals(boot.Vmm, vmm)) await EndAsync(vm, boot);
            throw new MachineExecRefusedException("The machine was taken over.", failure);
        }
        catch (Exception e) when (e is IOException or SocketException && !budget.IsCancellationRequested)
        {
            // A machine whose VMM just ended may not have been reaped yet: a moment for the reap, then the refusal says so.
            await Task.WhenAny(vmm.Exited, Task.Delay(TimeSpan.FromMilliseconds(200), CancellationToken.None));
            if (vmm.Exited.IsCompleted) throw new MachineExecRefusedException("The machine is not running.", e);
            throw;
        }
    }

    public ExecUser KillerOf(string key) => HasRoot(MachineProfile.KindOf(key)) ? ExecUser.Root : ExecUser.Agent;

    public bool TryGetRunningId(string key, out string id)
    {
        var folders = For(key);
        if (_machines.TryGetValue(folders.Id16, out var vm)
            && vm.Vmm is { Exited.IsCompleted: false }
            && !IsQuarantined(vm.Folders))
        {
            id = folders.Id16;
            return true;
        }
        id = "";
        return false;
    }

    public async Task<Stream> ConnectTcpAsync(string id, int port, CancellationToken ct)
    {
        if (!_machines.TryGetValue(id, out var vm) || vm.Vmm is not { Exited.IsCompleted: false } vmm)
            throw new SandboxTcpConnectException("The workspace machine is not running.");
        if (IsQuarantined(vm.Folders))
            throw new SandboxTcpConnectException(TakenOver);
        try
        {
            return await GuestClient.ConnectTcpAsync(t => ConnectAgentAsync(vm.Folders, t), vmm.Secret, port, ct);
        }
        catch (SockTamperedException e)
        {
            var failure = Quarantine(vm, e.Message, e);
            if (vm.Current is { } boot && ReferenceEquals(boot.Vmm, vmm)) await EndAsync(vm, boot);
            throw new SandboxTcpConnectException(TakenOver, failure);
        }
    }

    public Task<bool> IsGoneAsync(string id, CancellationToken ct) => Task.FromResult(!IsRunning(id));

    /// <summary>
    /// Runs <paramref name="work"/> under the key's machine gate (the one every boot, stop and removal of the machine takes), with its guest
    /// when its VMM runs: a workspace copy (<see cref="VmWorkspaceStore.FrozenCopyAsync"/>) or a restore, with nothing changing the machine meanwhile.
    /// </summary>
    public async Task<T> HoldAsync<T>(string key, Func<IGuestFreeze?, Task<T>> work, CancellationToken ct)
    {
        var folders = For(key);
        var vm = Entry(folders, key);
        await vm.Gate.WaitAsync(ct);
        try
        {
            return await work(vm.Current is { Vmm.Exited.IsCompleted: false } boot ? new GuestFreeze(this, vm, boot) : null);
        }
        finally
        {
            vm.Gate.Release();
        }
    }

    /// <summary>A service exec as root from the lower, to its end within <paramref name="ct"/>: its exit code (null: the guest gave none).</summary>
    private async Task<int?> RunRootAsync(Vm vm, IVmm vmm, IReadOnlyList<string> argv, CancellationToken ct)
    {
        await using var pending = await PrepareAsync(vm, vmm, ExecUser.Root, LowerHeads.ForRoot(argv), [], "/", ExecKind.Service, ct);
        await using var session = await pending.StartAsync(ct);
        await DrainAsync(session, ct);
        return await session.ExitCodeAsync(ct);
    }

    /// <summary>What a service exec may end with that is not an exit code: the guest gone, a broken stream, a refusal, its bound.</summary>
    private static bool IsExecFailure(Exception e) =>
        e is IOException or SocketException or OperationCanceledException or GuestProtocolException or MachineExecRefusedException or TimeoutException;

    /// <summary>
    /// One running machine's workspace, frozen for a copy and thawed after it, under the machine's gate (<see cref="HoldAsync{T}"/>). A
    /// thaw that does not answer that it thawed kills the VMM: a frozen guest is never left running. The freeze's bound is the
    /// shorter of the caller's (a copy's limit counts its freeze, not only its copy) and <see cref="FreezeTimeout"/> (the
    /// separate safety bound, there whatever the caller); a caller's cancellation is rethrown, so the copy ends TimedOut, not
    /// "the guest did not freeze it".
    /// </summary>
    private sealed class GuestFreeze(MicroVmBackend backend, Vm vm, Boot boot) : IGuestFreeze
    {
        /// <summary>Set as the <c>fsfreeze -f</c> request is issued: from then on its end is never certain, so a cancellation is ambiguous.</summary>
        private volatile bool _freezeIssued;

        public bool FreezeMayBeInFlight => _freezeIssued;

        public async Task<FreezeOutcome> FreezeAsync(CancellationToken ct)
        {
            using var safety = new CancellationTokenSource(MicroVmBackend.FreezeTimeout, backend._time);
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, safety.Token);
            try
            {
                if (await backend.RunRootAsync(vm, boot.Vmm, [Sync, "-f", MachineProfile.WorkspacePath], bound.Token) is not 0) return FreezeOutcome.NotFrozen;
            }
            catch (Exception e) when (IsExecFailure(e) && !ct.IsCancellationRequested)
            {
                // No freeze was asked for.
                return FreezeOutcome.NotFrozen;
            }
            try
            {
                _freezeIssued = true;
                return await backend.RunRootAsync(vm, boot.Vmm, [Fsfreeze, "-f", MachineProfile.WorkspacePath], bound.Token) switch
                {
                    0 => FreezeOutcome.Frozen,
                    null => FreezeOutcome.Unknown,
                    _ => FreezeOutcome.NotFrozen,
                };
            }
            catch (Exception e) when (IsExecFailure(e) && !ct.IsCancellationRequested)
            {
                return FreezeOutcome.Unknown;
            }
        }

        public async Task<bool> ThawAsync()
        {
            using (var bound = new CancellationTokenSource(FreezeTimeout, backend._time))
            {
                try
                {
                    if (await backend.RunRootAsync(vm, boot.Vmm, [Fsfreeze, "-u", MachineProfile.WorkspacePath], bound.Token) is 0) return true;
                }
                catch (Exception e) when (IsExecFailure(e))
                {
                }
            }
            backend._log.LogWarning("The workspace of the machine for {Workspace} could not be thawed after a copy, so its VMM is killed", vm.Key);
            if (!boot.Vmm.Exited.IsCompleted) await backend.EndAsync(vm, boot);
            return false;
        }
    }

    /// <summary>guest-busy, as root from the lower: 0 left running in the commands' cgroup (Podman's pause process aside). Throws when it cannot say.</summary>
    public async Task<bool> OnlyInfrastructureAsync(string id, CancellationToken ct)
    {
        if (!_machines.TryGetValue(id, out var vm) || vm.Vmm is not { Exited.IsCompleted: false } vmm)
            throw new InvalidOperationException("The machine is not running.");
        using var bound = new CancellationTokenSource(RemoveTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);
        await using var pending = await PrepareAsync(vm, vmm, ExecUser.Root, LowerHeads.Script(LowerHeads.GuestBusy), [], "/", ExecKind.Service, linked.Token);
        await using var session = await pending.StartAsync(linked.Token);
        var stdout = await DrainAsync(session, linked.Token);
        if (await session.ExitCodeAsync(linked.Token) is not 0
            || !int.TryParse(Encoding.ASCII.GetString(stdout).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var busy))
            throw new InvalidOperationException("The machine could not say what runs in it.");
        return busy == 0;
    }

    /// <summary>Not measured on microVMs yet (the plan's T11): false, as for a machine the backend cannot say about.</summary>
    public Task<bool> OutOfProcessIdsAsync(string id, long over, CancellationToken ct) => Task.FromResult(false);

    /// <summary>Not measured on microVMs yet (the plan's T11): every key is left out.</summary>
    public Task<IReadOnlyDictionary<string, long?>> DiskBytesAsync(IReadOnlyCollection<string> keys) =>
        Task.FromResult<IReadOnlyDictionary<string, long?>>(new Dictionary<string, long?>(StringComparer.Ordinal));

    /// <summary>The service's end: every VMM is killed and its reap waited for, all within <see cref="ReapWait"/>; a stuck one is logged.</summary>
    public async ValueTask DisposeAsync()
    {
        List<(Vm vm, Boot? boot)> running;
        lock (_spawning)
        {
            // From here no VMM is spawned (a boot in flight gets Stopping), and every one spawned before is in the snapshot.
            _closed = true;
            running = _machines.Values.Select(vm => (vm, boot: vm.Current)).Where(p => p.boot is { Vmm.Exited.IsCompleted: false }).ToList();
        }
        foreach (var (_, boot) in running)
        {
            boot!.Requested = true;
            boot.Vmm.Kill();
        }
        var all = Task.WhenAll(running.Select(p => p.boot!.Vmm.Exited));
        await Task.WhenAny(all, Task.Delay(ReapWait, _time));
        foreach (var (vm, boot) in running)
            if (boot!.Vmm.Exited.IsCompleted) Reaped(boot.Vmm);
            else
            {
                GiveUp(boot);
                _log.LogError("The machine for {Workspace} did not end when it was killed (VMM {Pid}); it is stuck", vm.Key, boot.Vmm.Pid);
            }
    }

    private bool IsRunning(string id) => _machines.TryGetValue(id, out var vm) && vm.Vmm is { Exited.IsCompleted: false };

    /// <summary>
    /// Kills the VMM (asked for: its end is not logged as unasked) and waits for its reap within <see cref="ReapWait"/>. True once it
    /// is reaped; false when it is not (logged once: the machine is stuck, still counted as running, and its key gets no other VMM).
    /// </summary>
    private async Task<bool> EndAsync(Vm vm, Boot boot)
    {
        boot.Requested = true;
        boot.Vmm.Kill();
        if (await ExitedWithinAsync(boot.Vmm, ReapWait)) return Reaped(boot.Vmm);
        GiveUp(boot);
        _log.LogError("The machine for {Workspace} did not end when it was killed (VMM {Pid}); it is stuck, still counted as running", vm.Key, boot.Vmm.Pid);
        return false;
    }

    /// <summary>
    /// The backend stops waiting for a VMM's reap: its watch disposes of the child when the reap comes at last (and does so now when it
    /// came in between).
    /// </summary>
    private static void GiveUp(Boot boot)
    {
        boot.Stuck = true;
        if (boot.Vmm.Exited.IsCompleted) Reaped(boot.Vmm);
    }

    private async Task<bool> ExitedWithinAsync(IVmm vmm, TimeSpan wait)
    {
        if (vmm.Exited.IsCompleted) return true;
        if (wait <= TimeSpan.Zero) return false;
        using var stop = new CancellationTokenSource();
        var delay = Task.Delay(wait, _time, stop.Token);
        var first = await Task.WhenAny(vmm.Exited, delay);
        await stop.CancelAsync();
        return first == vmm.Exited;
    }

    /// <summary>
    /// One connection to the agent: the machine's socket folder is opened and scanned, and the agent's socket is opened as itself and
    /// connected to through that descriptor, so no link is followed at any moment (<see cref="VmSockets"/>).
    /// </summary>
    private static async Task<Stream> ConnectAgentAsync(MachineFolders folders, CancellationToken ct)
    {
        using var sockets = VmSockets.Open(folders);
        using var agent = sockets.OpenAgent();
        return await agent.ConnectAsync(ct);
    }

    private static bool Reaped(IVmm vmm)
    {
        _ = vmm.DisposeAsync().AsTask();
        return true;
    }

    /// <summary>
    /// One line when the VMM ends, by its cause: <c>Requested</c> (the backend asked: a stop, a removal, a failed start, the service's
    /// end), <c>Exited</c> (it exited by itself, its guest's own reboot included) or <c>Killed</c> (a signal this backend did not send).
    /// Never anything the guest wrote.
    /// </summary>
    private async Task WatchAsync(Vm vm, Boot boot)
    {
        var exit = await boot.Vmm.Exited;
        await _delays.BeforeEndLoggedAsync();
        if (boot.Requested)
            _log.LogInformation("The machine for {Workspace} ended: {Cause}, exit status {Status}", vm.Key, VmEnd.Requested, exit.ExitCode);
        else if (exit.Cause == VmmEnd.GuestRebooted)
            _log.LogWarning("The machine for {Workspace} ended: {Cause}, its guest rebooted", vm.Key, VmEnd.Exited);
        else if (exit.ExitCode > 128)
            _log.LogWarning("The machine for {Workspace} ended: {Cause}, signal {Signal}", vm.Key, VmEnd.Killed, exit.ExitCode - 128);
        else
            _log.LogWarning("The machine for {Workspace} ended: {Cause}, exit status {Status}", vm.Key, VmEnd.Exited, exit.ExitCode);
        // A VMM given up on as stuck is reaped at last: its process handle goes now.
        if (boot.Stuck) Reaped(boot.Vmm);
    }

    /// <summary>A service exec's output to its end (stdout kept, at most 64 KiB; stderr dropped).</summary>
    private static async Task<byte[]> DrainAsync(IExecSession session, CancellationToken ct)
    {
        var buffer = new byte[GuestLimits.OutputBytes];
        using var stdout = new MemoryStream();
        while (true)
        {
            var read = await session.ReadAsync(buffer, ct);
            if (read.Stream == ExecStream.End) return stdout.ToArray();
            if (read.Stream == ExecStream.Stdout && stdout.Length < GuestLimits.OutputBytes) stdout.Write(buffer, 0, read.Count);
        }
    }

    private VmmSpec Spec(MachineFolders folders, MachineKind kind) => new(folders, kind switch
    {
        _ when HasRoot(kind) => GuestProfile.Person,
        MachineKind.Room => GuestProfile.Room,
        _ => GuestProfile.Scratch,
    }, _settings.Cpus, _settings.MemoryMb, _settings.PidsLimit, _settings.TmpfsMb, Layer: HasLayer(kind));

    /// <summary>
    /// Whether the kind's commands have root: a person's do, and a room's unless the installation turned it off
    /// (<see cref="SandboxSettings.RoomRoot"/>). Such a machine boots the guest's person profile, whoever's it is.
    /// </summary>
    private bool HasRoot(MachineKind kind) => kind == MachineKind.Person || (kind == MachineKind.Room && _settings.RoomRoot);

    /// <summary>A person's and a room's machine keep a layer (the overlay upper of <c>/</c>); a scratch machine's is a tmpfs.</summary>
    private static bool HasLayer(MachineKind kind) => kind != MachineKind.Scratch;

    private static void DeleteQuietly(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static RootOfThisDecision Root(IDecision decision) =>
        decision as RootOfThisDecision ?? throw new ArgumentException("Not a decision of this backend's.", nameof(decision));

    /// <summary>Why a machine's VMM ended, as the log says it.</summary>
    internal enum VmEnd { Requested, Exited, Killed }

    /// <summary>One machine folder's entry: its gate (one lifecycle call at a time), its VMM, and what its boots have shown.</summary>
    private sealed class Vm(MachineFolders folders, string key)
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public MachineFolders Folders { get; } = folders;
        public string Key { get; } = key;
        /// <summary>The last boot of the machine (its VMM reaped or not).</summary>
        public Boot? Current { get; private set; }
        /// <summary>The last VMM spawned for the machine (reaped or not).</summary>
        public IVmm? Vmm => Current?.Vmm;
        /// <summary>The <c>PATH</c> of the root image its VMM booted.</summary>
        public string PathVariable { get; private set; } = "";
        /// <summary>Boots in a row whose guest did not answer in time, the VMM alive.</summary>
        public int HelloFailures;

        public Boot Started(IVmm vmm, string path)
        {
            PathVariable = path;
            return Current = new Boot(vmm);
        }
    }

    /// <summary>
    /// One VMM and what this backend asked of it. The flags belong to the VMM, not to the machine: a stop's watch can run after the
    /// machine has a new VMM, and must still say its own VMM's end was asked for.
    /// </summary>
    private sealed class Boot(IVmm vmm)
    {
        public IVmm Vmm { get; } = vmm;
        /// <summary>This backend asked the VMM to end (a stop, a removal, a failed start, the service's end).</summary>
        public volatile bool Requested;
        /// <summary>The backend stopped waiting for this VMM's reap (<see cref="MicroVmBackend.GiveUp"/>).</summary>
        public volatile bool Stuck;
    }

    /// <summary>
    /// The root image as <c>root.json</c> says now, read at most once per decision. A command's that cannot be read throws; a pass's is
    /// null (logged), and the pass then removes no machine for its image.
    /// </summary>
    private sealed class RootOfThisDecision(bool pass, Func<RootImage> read, ILogger log) : IDecision
    {
        private readonly Lazy<RootImage?> _root = new(() =>
        {
            try
            {
                return read();
            }
            catch (Exception e) when (pass && e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                log.LogWarning("Could not read the microVMs' root image: {ExceptionType}", e.GetType().Name);
                return null;
            }
        });

        public Task<RootImage?> GetAsync(CancellationToken ct) => Task.FromResult(_root.Value);

        public async Task<RootImage> RequiredAsync(CancellationToken ct) =>
            await GetAsync(ct) ?? throw new InvalidOperationException("The microVMs' root image could not be read.");
    }
}
