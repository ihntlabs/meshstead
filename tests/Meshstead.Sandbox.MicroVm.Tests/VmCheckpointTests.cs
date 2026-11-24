using System.Diagnostics;
using System.Security.Cryptography;
using Meshstead.GuestProtocol;
using Meshstead.Sandbox;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.MicroVm;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// A delay seam that holds one step of a workspace copy (<see cref="IRunnerDelays.AtCopyStepAsync"/>) until it is let go, once: armed for
/// any copy, or only for a restore's own copy (armed at its <see cref="IRunnerDelays.BeforeRestoreAsync"/>, after its "before undo"
/// copy), or at that point itself.
/// </summary>
internal sealed class CopyHold : IRunnerDelays
{
    private const int None = -1, AtBeforeRestore = 100, InRestore = 200;
    private int _armed = None;
    private int _inRestore = None;
    private readonly TaskCompletionSource _hold = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Set when the held step is reached.</summary>
    public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task BeforeContainerReadyAsync() => Task.CompletedTask;
    public Task BeforeSnapshotAsync() => Task.CompletedTask;

    public void Arm(CopyStep step) => Volatile.Write(ref _armed, (int)step);

    /// <summary>Holds the restore's own copy at <paramref name="step"/>, not the "before undo" copy that comes first.</summary>
    public void ArmInRestore(CopyStep step) => (_inRestore, _armed) = ((int)step, InRestore);

    public void ArmBeforeRestore() => Volatile.Write(ref _armed, AtBeforeRestore);

    public Task AtCopyStepAsync(CopyStep step) => Hit((int)step);

    public Task BeforeRestoreAsync()
    {
        if (Interlocked.CompareExchange(ref _armed, _inRestore, InRestore) == InRestore) return Task.CompletedTask;
        return Hit(AtBeforeRestore);
    }

    private Task Hit(int at)
    {
        if (Interlocked.CompareExchange(ref _armed, None, at) != at) return Task.CompletedTask;
        Reached.TrySetResult();
        return _hold.Task;
    }

    public void Release() => _hold.TrySetResult();
}

/// <summary>
/// A delay seam that throws a fault at one step of a workspace copy (<see cref="IRunnerDelays.AtCopyStepAsync"/>), once: armed for any
/// copy, or only for a restore's own steps (armed at its <see cref="IRunnerDelays.BeforeRestoreAsync"/>, after its "before undo"
/// point), the shape of <see cref="CopyHold"/> with a fault where it holds: for proving a post-commit step's failure changes
/// nothing of the copy's result.
/// </summary>
internal sealed class CopyFault : IRunnerDelays
{
    private const int None = -1, AtBeforeRestore = 100, InRestore = 200;
    private int _armed = None;
    private int _inRestore = None;
    private readonly List<CopyStep> _seen = new();
    private readonly object _seenGate = new();

    /// <summary>Holds nothing; this seam faults instead of holding, so this is never waited on.</summary>
    public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Whether <paramref name="step"/> was asked for after the last <paramref name="after"/> (e.g. the fsync attempted after the faulted rename).</summary>
    public bool SawAfter(CopyStep after, CopyStep step)
    {
        lock (_seenGate)
        {
            var last = _seen.FindLastIndex(s => s == after);
            return last >= 0 && _seen.Skip(last + 1).Contains(step);
        }
    }

    public Task BeforeContainerReadyAsync() => Task.CompletedTask;
    public Task BeforeSnapshotAsync() => Task.CompletedTask;

    /// <summary>Faults at the first copy that reaches <paramref name="step"/>.</summary>
    public void Arm(CopyStep step) => Volatile.Write(ref _armed, (int)step);

    /// <summary>Faults at the restore's own <paramref name="step"/>, not at the "before undo" point's steps that come first.</summary>
    public void ArmInRestore(CopyStep step) => (_inRestore, _armed) = ((int)step, InRestore);

    public Task AtCopyStepAsync(CopyStep step) => Hit((int)step);

    public Task BeforeRestoreAsync()
    {
        if (Interlocked.CompareExchange(ref _armed, _inRestore, InRestore) == InRestore) return Task.CompletedTask;
        return Hit(AtBeforeRestore);
    }

    private Task Hit(int at)
    {
        lock (_seenGate) _seen.Add((CopyStep)at);
        if (Interlocked.CompareExchange(ref _armed, None, at) != at) return Task.CompletedTask;
        Reached.TrySetResult();
        throw new IOException("A fault at a copy step.");
    }
}

/// <summary>
/// Undo on microVMs where no guest is needed to show it (the plan's T10 rows 4, 5 and 8, and a restore whose copy fails), on stand-in
/// VMMs (<see cref="FakeLauncher"/>) with the product's own images, copies and renames: these run everywhere.
/// </summary>
public sealed class VmCheckpointDecisionTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Row 4: the service stopped at each step of a restore (after its "before undo" point, after the link of it, after the copy, after
    /// its fsync, after the rename) leaves a <c>workspace.img</c> that is the old one or the new one, whole; the "before undo" point is a
    /// hard link of the image it was (its bytes are the old image's); the next start sweeps every <c>.partial</c>, and the workspace's
    /// next command runs. After the link, the restore is done again and redone: the kept link is the way back.
    /// </summary>
    [Theory]
    [InlineData("after the before-undo point")]
    [InlineData("after the link")]
    [InlineData("after the copy")]
    [InlineData("after the fsync")]
    [InlineData("after the rename")]
    public async Task restore_survives_a_crash_at_every_step(string step)
    {
        var egress = SandboxEgressArgs.NewFolder();
        var prefix = VmRig.NewPrefix();
        var key = VmRig.NewKey(MachineKind.Person);
        try
        {
            var hold = new CopyHold();
            MachineFolders folders;
            string old, restored;
            var x = CheckpointId.ForTurn(Guid.NewGuid());
            var before = CheckpointId.BeforeUndoOf(x);
            await using (var first = await VmRig.FakeAsync(Idle(new FakeLauncher()), new SteppedClock(), hold, egressFolder: egress, prefix: prefix, freeBytes: Plenty))
            {
                folders = first.Folders(key);
                (await first.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);
                await MarkAsync(folders.WorkspaceImage, "at the undo point");
                (await first.Runner.RunAsync(Spec(key) with { Checkpoint = x }, Ct).WaitAsync(Bound, Ct)).Checkpoint.ShouldBe(CheckpointState.Created);
                await MarkAsync(folders.WorkspaceImage, "after the undo point");
                restored = await HashAsync(Point(folders, x));
                old = await HashAsync(folders.WorkspaceImage);
                old.ShouldNotBe(restored, "control: the workspace changed after its undo point");

                switch (step)
                {
                    case "after the before-undo point": hold.ArmBeforeRestore(); break;
                    case "after the link": hold.Arm(CopyStep.Linked); break;
                    case "after the copy": hold.ArmInRestore(CopyStep.Copied); break;
                    case "after the fsync": hold.ArmInRestore(CopyStep.Synced); break;
                    default: hold.ArmInRestore(CopyStep.Renamed); break;
                }
                // The service "crashes" here: the restore is held at the step for good, and the service ends under it.
                _ = first.Runner.RestoreAsync(key, x, Ct);
                await hold.Reached.Task.WaitAsync(Bound, Ct);

                File.Exists(folders.WorkspaceImage).ShouldBeTrue($"there is no workspace.img {step}");
                var now = await HashAsync(folders.WorkspaceImage);
                now.ShouldBeOneOf([old, restored], $"workspace.img {step} is neither the old image nor the undo point");
                now.ShouldBe(step == "after the rename" ? restored : old, $"workspace.img {step}");
                // The "before undo" point was made and linked before the restore's own copy began: the image it holds is the old one.
                (await HashAsync(Point(folders, before))).ShouldBe(old, $"the before-undo point {step} is not the old image's bytes");
                if (step is "after the copy" or "after the fsync")
                    File.Exists(folders.WorkspaceImage + ".partial").ShouldBeTrue("control: the restore's copy is cut short at this step");
                else
                    Directory.EnumerateFiles(folders.Root, "*.partial", SearchOption.AllDirectories).ShouldBeEmpty($"a copy cut short was left {step}");
            }

            await using var second = await VmRig.FakeAsync(Idle(new FakeLauncher()), new SteppedClock(), egressFolder: egress, prefix: prefix, freeBytes: Plenty);
            Directory.EnumerateFiles(folders.Root, "*.partial", SearchOption.AllDirectories).ShouldBeEmpty("the next start left a copy that was cut short");
            (await HashAsync(folders.WorkspaceImage)).ShouldBe(step == "after the rename" ? restored : old, "the next start changed the workspace");
            File.Exists(Point(folders, x)).ShouldBeTrue("the undo point went");
            (await HashAsync(Point(folders, before))).ShouldBe(old, "the before-undo point changed or went");
            (await second.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited, "the workspace's next command did not run");
            if (step == "after the link")
            {
                // The link a crashed restore left is the way back from the undo it never finished: the restore is done again, then redone.
                (await second.Runner.RestoreAsync(key, x, Ct).WaitAsync(Bound, Ct)).ShouldBeTrue("the restore was not done again");
                (await HashAsync(folders.WorkspaceImage)).ShouldBe(restored, "the restore-again did not put the undo point back");
                (await second.Runner.RestoreAsync(key, before, Ct).WaitAsync(Bound, Ct)).ShouldBeTrue("the redo did not run");
                (await HashAsync(folders.WorkspaceImage)).ShouldBe(old, "the redo did not give the workspace back");
                File.Exists(Point(folders, before)).ShouldBeFalse("the redo did not drop the before-undo point it used");
            }
            second.Audit().ShouldBeEmpty();
        }
        finally
        {
            if (Directory.Exists(egress)) Directory.Delete(egress, recursive: true);
        }
    }

    /// <summary>
    /// The Critical row: a fault at a step after the restore's rename committed (the <c>workspace.img</c> is the undo point
    /// already) is honest — the restore is <see cref="RestoreOutcome.Restored"/>: nothing is failed, nothing is undone, and the
    /// "before undo" point (the only copy of what the workspace was) is not dropped. Against the old code the same fault reported
    /// <c>NothingRestored</c> and deleted the redo.
    /// </summary>
    [Fact]
    public async Task a_fault_after_the_rename_committed_is_honest()
    {
        var fault = new CopyFault();
        await using var rig = await VmRig.FakeAsync(Idle(new FakeLauncher()), new SteppedClock(), fault, freeBytes: Plenty);
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);
        var x = CheckpointId.ForTurn(Guid.NewGuid());
        (await rig.Runner.RunAsync(Spec(key) with { Checkpoint = x }, Ct).WaitAsync(Bound, Ct)).Checkpoint.ShouldBe(CheckpointState.Created);
        await MarkAsync(folders.WorkspaceImage, "after the undo point");
        var old = await HashAsync(folders.WorkspaceImage);
        var restored = await HashAsync(Point(folders, x));

        fault.ArmInRestore(CopyStep.Renamed);
        (await rig.Runner.RestoreAsync(key, x, Ct).WaitAsync(Bound, Ct)).ShouldBeTrue("a restore whose rename committed was not Restored");
        fault.SawAfter(CopyStep.Renamed, CopyStep.Fsynced).ShouldBeTrue("the folder fsync was skipped by the fault at the rename's step");
        (await HashAsync(folders.WorkspaceImage)).ShouldBe(restored, "the workspace is not the undo point");
        File.Exists(Point(folders, CheckpointId.BeforeUndoOf(x))).ShouldBeTrue("the only redo copy was dropped");
        (await HashAsync(Point(folders, CheckpointId.BeforeUndoOf(x)))).ShouldBe(old, "the redo is not what the workspace was");
        (await rig.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited, "the workspace's next command did not run");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// The binding plan's "before undo" point is a hard link of the workspace's own image, not another copy: it shares the image's
    /// inode (its bytes are the image's), it costs no copy, and undoing the undo (the redo) puts those very bytes back and drops the
    /// link. A mutation that makes a full copy instead of the link fails the inode row.
    /// </summary>
    [Fact]
    public async Task the_before_undo_point_is_a_hard_link_of_the_image()
    {
        await using var rig = await VmRig.FakeAsync(Idle(new FakeLauncher()), new SteppedClock(), freeBytes: Plenty);
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);
        var x = CheckpointId.ForTurn(Guid.NewGuid());
        var before = CheckpointId.BeforeUndoOf(x);
        (await rig.Runner.RunAsync(Spec(key) with { Checkpoint = x }, Ct).WaitAsync(Bound, Ct)).Checkpoint.ShouldBe(CheckpointState.Created);
        await MarkAsync(folders.WorkspaceImage, "after the undo point");
        var old = await HashAsync(folders.WorkspaceImage);
        var image = await InodeAsync(folders.WorkspaceImage);

        (await rig.Runner.RestoreAsync(key, x, Ct).WaitAsync(Bound, Ct)).ShouldBeTrue();
        (await InodeAsync(Point(folders, before))).ShouldBe(image, "the before-undo point is not a hard link of the image it saved");
        (await HashAsync(Point(folders, before))).ShouldBe(old, "the before-undo point's bytes are not the saved image's");
        var redo = await InodeAsync(folders.WorkspaceImage);
        redo.ShouldNotBe(image, "control: the restore replaced the image");

        (await rig.Runner.RestoreAsync(key, before, Ct).WaitAsync(Bound, Ct)).ShouldBeTrue("the redo did not run");
        (await HashAsync(folders.WorkspaceImage)).ShouldBe(old, "the redo did not put the saved image back");
        // The redo is a copy of the link's bytes over the image (the one copy primitive), so a new inode: the bytes are the proof.
        File.Exists(Point(folders, before)).ShouldBeFalse("the redo did not drop the before-undo point it used");
        File.Exists(Point(folders, x)).ShouldBeTrue("the redo dropped the undo point");
        (await rig.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited, "the workspace's next command did not run");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// A copy's limit bounds its freeze, not only its copy: the guest's <c>sync -f</c> is stalled for good; the copy ends
    /// <see cref="SnapshotOutcome.TimedOut"/> at the caller's 5 s (stepped), far inside the freeze's own 10 s safety bound, and the
    /// guest is not frozen (its next command runs). Against the old code the freeze ignored the caller's limit and the copy did not
    /// end before that 10 s safety bound (and reported Failed, not TimedOut).
    /// </summary>
    [Fact]
    public async Task a_copy_limit_bounds_the_freeze_as_well_as_the_copy()
    {
        var fake = Idle(new FakeLauncher());
        var clock = new SteppedClock();
        fake.Configure = v => v.Answer = async e =>
        {
            if (e.IsGuestBusy)
            {
                await e.StdoutAsync("0\n");
                await e.ExitAsync(0);
                return;
            }
            if (e.Request.User == ExecRequest.RootUser && e.Request.Argv.Any(a => a.EndsWith(MicroVmBackend.Sync, StringComparison.Ordinal)))
            {
                // The freeze's sync never answers: only a bound of the copy's can end it.
                await e.Vmm.Exited;
                return;
            }
            if (e.IsCommand)
            {
                await e.StdoutAsync("4242 0\nok\n");
                await e.ExitAsync(0);
                return;
            }
            await FakeVmm.DefaultAnswer(e);
        };
        await using var rig = await VmRig.FakeAsync(fake, clock, freeBytes: Plenty);
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);
        (await rig.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);

        var taking = rig.Backend.Workspaces.SnapshotAsync(key, CheckpointId.ForTurn(Guid.NewGuid()),
            replace: false, keep: 0, maxAgeMinutes: 0, TimeSpan.FromSeconds(5), Ct);
        var advanced = TimeSpan.Zero;
        while (!taking.IsCompleted)
        {
            advanced += TimeSpan.FromSeconds(1);
            advanced.ShouldBeLessThan(TimeSpan.FromSeconds(30), "the copy never ended");
            clock.Advance(TimeSpan.FromSeconds(1));
            // Let the cancelled continuations run before the next step (the stepped clock itself waits for no one).
            await Task.Delay(TimeSpan.FromMilliseconds(20), Ct);
        }

        (await taking.WaitAsync(Bound, Ct)).Outcome.ShouldBe(SnapshotOutcome.TimedOut, "the caller's limit did not end the copy as its freeze");
        advanced.ShouldBeLessThan(TimeSpan.FromSeconds(8), "the freeze's own safety bound, not the caller's limit, is what ended it");
        Directory.EnumerateFileSystemEntries(folders.Checkpoints).ShouldBeEmpty("a stalled freeze copied something");
        (await rig.RunAsync(key, "echo ok > /workspace/ok && cat /workspace/ok").WaitAsync(Bound, Ct)).Stdout.ShouldBe("ok\n",
            "the guest was left frozen or its machine lost");
        rig.Audit().ShouldBeEmpty();
    }


    /// <summary>
    /// A scripted guest freeze whose transport dies the moment the caller's bound fires: it surfaces an IOException (not
    /// OperationCanceledException) with the caller's cancellation already in flight, after the freeze request may have reached
    /// the guest. The copy must still take the ambiguous path — the guest is thawed, never left frozen — and the caller's own
    /// timeout (TimedOut, not Failed) is what is reported.
    /// </summary>
    [Fact]
    public async Task a_transport_failure_during_fsfreeze_after_caller_timeout_thaws_the_guest()
    {
        var guest = new TransportDiesFreeze();
        var clock = new SteppedClock();
        var egress = SandboxEgressArgs.NewFolder();
        try
        {
            var store = NewStore(egress, new PassThroughHold(guest), clock, out var key, out var folders);
            var taking = store.FrozenCopyAsync(key, Point(folders, CheckpointId.ForTurn(Guid.NewGuid())),
                replace: false, TimeSpan.FromSeconds(5), CancellationToken.None);
            var advanced = TimeSpan.Zero;
            while (!taking.IsCompleted)
            {
                advanced += TimeSpan.FromSeconds(1);
                advanced.ShouldBeLessThan(TimeSpan.FromSeconds(30), "the copy never ended");
                clock.Advance(TimeSpan.FromSeconds(1));
                // Let the cancelled continuations run before the next step (the stepped clock itself waits for no one).
                await Task.Delay(TimeSpan.FromMilliseconds(20), Ct);
            }

            (await taking.WaitAsync(Bound, Ct)).Outcome.ShouldBe(SnapshotOutcome.TimedOut,
                "a transport failure after the caller's timeout was reported as the copy's failure, not the caller's");
            guest.Thawed.ShouldBeTrue("a freeze request that may have landed left the guest frozen");
        }
        finally
        {
            if (Directory.Exists(egress)) Directory.Delete(egress, recursive: true);
        }
    }

    /// <summary>
    /// The ordering the frozen copy depends on, with the freeze under the row's control: while the freeze is held (its answer
    /// not given), a running machine's copy must not have begun — no partial, no target. The moment the freeze answers, the copy
    /// proceeds. A freeze that reports Frozen without ever asking the guest starts the copy at once and fails the row
    /// deterministically.
    /// </summary>
    [Fact]
    public async Task a_running_disks_copy_waits_for_the_freeze()
    {
        var fake = new FakeLauncher();
        var clock = new SteppedClock();
        var freezeArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Configure = v => v.Answer = async e =>
        {
            if (e.IsGuestBusy)
            {
                await e.StdoutAsync("0\n");
                await e.ExitAsync(0);
                return;
            }
            if (e.Request.User == ExecRequest.RootUser && e.Request.Argv.Contains("-f")
                && e.Request.Argv.Any(a => a.EndsWith(MicroVmBackend.Fsfreeze, StringComparison.Ordinal)))
            {
                // The freeze request arrives and is not answered until the row lets it go.
                freezeArrived.TrySetResult();
                await gate.Task;
                await e.ExitAsync(0);
                return;
            }
            await FakeVmm.DefaultAnswer(e);
        };
        await using var rig = await VmRig.FakeAsync(fake, clock, freeBytes: _ => 100L << 30);
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);
        (await rig.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);

        var name = CheckpointId.ForTurn(Guid.NewGuid());
        var target = Point(folders, name);
        var taking = rig.Backend.Workspaces.SnapshotAsync(key, name, replace: false, keep: 0, maxAgeMinutes: 0,
            TimeSpan.FromMinutes(10), Ct);
        var first = await Task.WhenAny(freezeArrived.Task, taking).WaitAsync(Bound, Ct);
        first.ShouldBe(freezeArrived.Task, "the copy reached its copy phase before the freeze answered");
        File.Exists(target).ShouldBeFalse("a copy landed before the freeze answered");
        File.Exists(target + ".partial").ShouldBeFalse("a copy began before the freeze answered");
        gate.TrySetResult();

        (await taking.WaitAsync(Bound, Ct)).Outcome.ShouldBe(SnapshotOutcome.Made);
        File.Exists(target).ShouldBeTrue("the copy did not run after the freeze answered");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>A guest freeze whose request is in flight when the caller's bound fires and whose transport then dies:
    /// an IOException with the caller's cancellation already in flight — the shape the store must treat as ambiguous.</summary>
    private sealed class TransportDiesFreeze : IGuestFreeze
    {
        public bool Thawed { get; private set; }
        public bool FreezeMayBeInFlight => true;

        public async Task<FreezeOutcome> FreezeAsync(CancellationToken ct)
        {
            try
            {
                await Task.Delay(System.Threading.Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                // The caller's bound fired; the request may already be in flight at the guest.
            }
            throw new IOException("The transport died as the caller's bound fired.");
        }

        public Task<bool> ThawAsync()
        {
            Thawed = true;
            return Task.FromResult(true);
        }
    }

    /// <summary>The machine hold that hands the scripted guest freeze to the store's copy, nothing else.</summary>
    private sealed class PassThroughHold(IGuestFreeze guest) : IMachineHold
    {
        public Task<T> HoldAsync<T>(string key, Func<IGuestFreeze?, Task<T>> work, CancellationToken ct) => work(guest);
    }

    /// <summary>A workspace store of its own around one key's folders (its image made), with the given machine hold and clock.</summary>
    private static VmWorkspaceStore NewStore(string egress, IMachineHold machines, TimeProvider time, out string key, out MachineFolders folders)
    {
        var settings = new SandboxSettings
        {
            Token = new string('t', SandboxSettings.MinTokenLength),
            Backend = SandboxSettings.BackendMicroVm,
            EgressDirectory = egress,
            EgressToken = SandboxEgressArgs.Token,
            EgressCore = "127.0.0.1:9",
            VmDirectory = Path.Join(egress, "vm"),
            Prefix = VmRig.NewPrefix(),
            MemoryMb = 512,
            Cpus = 1,
            WorkspaceDiskGb = 1,
            LayerDiskGb = 1,
            TotalMemoryMb = 0,
        };
        key = VmRig.NewKey(MachineKind.Person);
        folders = MachineFolders.For(settings.VmDirectory, settings.Prefix, key);
        folders.Create();
        MachineKeyFile.Write(folders, key);
        MachineFolders.CreateSparseExt4(folders.WorkspaceImage, 1, GuestUsers.Agent, CancellationToken.None).GetAwaiter().GetResult();
        return new VmWorkspaceStore(settings, settings.VmDirectory, machines, new NoRunnerDelays(), time, _ => 100L << 30,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    }

    /// <summary>
    /// Row 5: a workspace image missing beside an undo point (or a copy cut short) is the command's error, never an empty disk: when its
    /// kept machine wakes, when its machine is made again, and when only a <c>.partial</c> is beside it. The layer stays.
    /// </summary>
    [Fact]
    public async Task a_missing_image_beside_undo_points_is_an_error_not_an_empty_disk()
    {
        var fake = Idle(new FakeLauncher());
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(fake, clock, freeBytes: Plenty);
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);
        (await rig.Runner.RunAsync(Spec(key) with { Checkpoint = CheckpointId.ForTurn(Guid.NewGuid()) }, Ct).WaitAsync(Bound, Ct))
            .Checkpoint.ShouldBe(CheckpointState.Created, "control: the key has an undo point");
        clock.Advance(TimeSpan.FromSeconds(rig.Settings.IdleSeconds + 1));
        (await rig.Machines.ReapIdleAsync(Ct).WaitAsync(Bound, Ct)).ShouldBe(1, "control: the machine did not go to sleep");
        var layer = await InodeAsync(folders.LayerImage);
        File.Delete(folders.WorkspaceImage);

        // The kept machine wakes.
        (await Should.ThrowAsync<InvalidOperationException>(() => rig.RunAsync(key, "true").WaitAsync(Bound, Ct))).Message
            .ShouldBe(VmWorkspaceStore.DiskMissing, "a sleeping machine whose disk is missing was woken");
        File.Exists(folders.WorkspaceImage).ShouldBeFalse("an empty disk was made in place of the missing one");
        (await InodeAsync(folders.LayerImage)).ShouldBe(layer, "the missing disk cost the machine its layer");

        // Its machine is made again (a new root image replaces a sleeping one, say).
        (await rig.Backend.RemoveAsync(folders.Id16, key)).ShouldBeTrue();
        (await Should.ThrowAsync<InvalidOperationException>(() => rig.RunAsync(key, "true").WaitAsync(Bound, Ct))).Message
            .ShouldBe(VmWorkspaceStore.DiskMissing, "a new machine was made with an empty disk beside the undo point");
        File.Exists(folders.WorkspaceImage).ShouldBeFalse("an empty disk was made beside the undo point");

        // Only a copy cut short beside it (no undo point).
        foreach (var point in Directory.EnumerateFiles(folders.Checkpoints)) File.Delete(point);
        await File.WriteAllTextAsync(folders.WorkspaceImage + ".partial", "a copy cut short", Ct);
        (await Should.ThrowAsync<InvalidOperationException>(() => rig.RunAsync(key, "true").WaitAsync(Bound, Ct))).Message
            .ShouldBe(VmWorkspaceStore.DiskMissing, "a new machine was made with an empty disk beside a copy cut short");
        File.Exists(folders.WorkspaceImage).ShouldBeFalse("an empty disk was made beside a copy cut short");

        // Control: with no workspace state at all, a fresh disk is made.
        File.Delete(folders.WorkspaceImage + ".partial");
        (await rig.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);
        File.Exists(folders.WorkspaceImage).ShouldBeTrue("control: a key with no workspace state got no disk");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>Row 8: below the free-space floor no undo point is taken (the command still runs) and the status says so; above it one is.</summary>
    [Fact]
    public async Task below_the_floor_no_undo_point_is_taken()
    {
        var free = ((long)VmWorkspaceStore.FreeFloorGb << 30) - 1;
        await using var rig = await VmRig.FakeAsync(new FakeLauncher(), new SteppedClock(), freeBytes: _ => Volatile.Read(ref free));
        var key = VmRig.NewKey(MachineKind.Person);
        var x = CheckpointId.ForTurn(Guid.NewGuid());

        var below = await rig.Runner.RunAsync(Spec(key) with { Checkpoint = x }, Ct).WaitAsync(Bound, Ct);

        below.End.ShouldBe(RunEnd.Exited, "the command did not run");
        below.Checkpoint.ShouldBe(CheckpointState.Failed, "an undo point was taken below the floor");
        Directory.EnumerateFileSystemEntries(rig.Folders(key).Checkpoints).ShouldBeEmpty("something was written below the floor");
        (await rig.Runner.StatusAsync(Ct)).Warnings.ShouldContain(
            "The disk that holds the machines has 4 GB free; undo points are not taken below 5 GB.");

        Volatile.Write(ref free, (long)VmWorkspaceStore.FreeFloorGb << 30);
        var above = await rig.Runner.RunAsync(Spec(key) with { Checkpoint = x }, Ct).WaitAsync(Bound, Ct);
        above.Checkpoint.ShouldBe(CheckpointState.Created, "control: no undo point at the floor");
        (await rig.Runner.StatusAsync(Ct)).Warnings.ShouldNotContain(w => w.StartsWith("The disk that holds the machines", StringComparison.Ordinal));
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// A restore whose copy fails (the undo point cannot be read) is <see cref="RestoreOutcome.Failed"/>: the host says nothing was
    /// restored (not half restored), the workspace is the one it was, no <c>.partial</c> is left, and the "before undo" copy it wrote is dropped.
    /// </summary>
    [Fact]
    public async Task a_restore_whose_copy_fails_changes_nothing_and_says_so()
    {
        await using var rig = await VmRig.FakeAsync(Idle(new FakeLauncher()), new SteppedClock(), freeBytes: Plenty);
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);
        var x = CheckpointId.ForTurn(Guid.NewGuid());
        (await rig.Runner.RunAsync(Spec(key) with { Checkpoint = x }, Ct).WaitAsync(Bound, Ct)).Checkpoint.ShouldBe(CheckpointState.Created);
        await MarkAsync(folders.WorkspaceImage, "after the undo point");
        var before = await HashAsync(folders.WorkspaceImage);
        File.SetUnixFileMode(Point(folders, x), UnixFileMode.None);
        try
        {
            Should.Throw<UnauthorizedAccessException>(() => File.OpenRead(Point(folders, x)).Dispose(), "precondition: the undo point cannot be read (the row runs as root?)");

            var failure = await Should.ThrowAsync<CheckpointFailedException>(() => rig.Runner.RestoreAsync(key, x, Ct).WaitAsync(Bound, Ct));

            failure.Message.ShouldBe(Checkpoints.NothingRestored);
            failure.HalfRestored.ShouldBeFalse("a restore that changed nothing was said to be half done");
            (await HashAsync(folders.WorkspaceImage)).ShouldBe(before, "the workspace changed");
            File.Exists(folders.WorkspaceImage + ".partial").ShouldBeFalse("the failed copy was left");
            File.Exists(Point(folders, CheckpointId.BeforeUndoOf(x))).ShouldBeFalse("the before-undo copy of a restore that changed nothing was kept");
        }
        finally
        {
            File.SetUnixFileMode(Point(folders, x), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        (await rig.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited, "the workspace's next command did not run");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// The "before undo" link shares the image's inode, so the image is synced before it is linked, and an image that cannot be synced
    /// is not linked: the restore changes nothing and says so. The image here is a link to a file whose <c>fsync</c> the kernel refuses
    /// (<c>/proc/version</c>, EINVAL), so a sync that is never issued, or whose failure is dropped, lets the restore through.
    /// </summary>
    [Fact]
    public async Task an_image_that_cannot_be_synced_is_not_linked_and_nothing_is_restored()
    {
        await using var rig = await VmRig.FakeAsync(Idle(new FakeLauncher()), new SteppedClock(), freeBytes: Plenty);
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);
        var x = CheckpointId.ForTurn(Guid.NewGuid());
        (await rig.Runner.RunAsync(Spec(key) with { Checkpoint = x }, Ct).WaitAsync(Bound, Ct)).Checkpoint.ShouldBe(CheckpointState.Created);
        var kept = folders.WorkspaceImage + ".kept";
        File.Move(folders.WorkspaceImage, kept);
        File.CreateSymbolicLink(folders.WorkspaceImage, "/proc/version");

        var failure = await Should.ThrowAsync<CheckpointFailedException>(() => rig.Runner.RestoreAsync(key, x, Ct).WaitAsync(Bound, Ct));

        failure.Message.ShouldBe("The checkpoint could not be restored; the workspace's files were not changed.");
        failure.HalfRestored.ShouldBeFalse("a restore that changed nothing was said to be half done");
        new FileInfo(folders.WorkspaceImage).LinkTarget.ShouldBe("/proc/version", "the image was replaced");
        Directory.EnumerateFiles(folders.Checkpoints).ShouldBe([Point(folders, x)], "an image that was not synced was linked");

        // Control: the same restore of an image that can be synced works.
        File.Move(kept, folders.WorkspaceImage, overwrite: true);
        (await rig.Runner.RestoreAsync(key, x, Ct).WaitAsync(Bound, Ct)).ShouldBeTrue("control: the restore did not run");
        File.Exists(Point(folders, CheckpointId.BeforeUndoOf(x))).ShouldBeTrue("control: no before-undo point was made");
        rig.Audit().ShouldBeEmpty();
    }

    private static long Plenty(string path) => 100L << 30;

    private static RunSpec Spec(string key) => new(key, ["echo", "hi"], null, Timeout, 1000, null);

    internal static string Point(MachineFolders folders, string id) => Path.Combine(folders.Checkpoints, id + ".img");

    /// <summary>Writes a text into the first 512 bytes of a test image (outside ext4's superblock), so two copies differ.</summary>
    internal static async Task MarkAsync(string image, string text)
    {
        await using var file = new FileStream(image, FileMode.Open, FileAccess.Write);
        var bytes = new byte[512];
        System.Text.Encoding.ASCII.GetBytes(text).CopyTo(bytes, 0);
        await file.WriteAsync(bytes, Ct);
    }

    internal static async Task<string> HashAsync(string path)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, Ct));
    }

    internal static async Task<string> InodeAsync(string path) =>
        (await Run.Async("/usr/bin/stat", ["-c", "%i %w", path], TimeSpan.FromSeconds(10))).Stdout.Trim();

    /// <summary>A stand-in whose guest says it is idle (guest-busy prints 0) and otherwise answers as the default.</summary>
    private static FakeLauncher Idle(FakeLauncher fake)
    {
        fake.Configure = v => v.Answer = async e =>
        {
            if (e.IsGuestBusy)
            {
                await e.StdoutAsync("0\n");
                await e.ExitAsync(0);
                return;
            }
            await FakeVmm.DefaultAnswer(e);
        };
        return fake;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}

/// <summary>
/// Undo on real microVMs (the plan's T10 rows 1-3, 6, 7, 9 and 10): frozen copies of a running guest's workspace, through the host's own
/// pieces (<see cref="VmRig.KvmAsync"/>) and the product's launcher. Run as the KVM test account (<c>remote-test-vm.sh</c>).
/// </summary>
[Collection("kvm")]
public sealed class VmCheckpointTests(KvmFixture kvm)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(120);

    /// <summary>
    /// A caller's time running out while the <c>fsfreeze -f</c> request itself is in flight: the freeze may have reached the
    /// guest, so the workspace is thawed (never a guest left frozen, never a later write hanging on one) before the caller's
    /// <see cref="SnapshotOutcome.TimedOut"/> is reported. The guest answers the sync and never answers the freeze; the copy
    /// ends TimedOut at the caller's 5 s (stepped), the thaw request is seen by the guest, and the machine answers afterwards.
    /// </summary>
    [Fact]
    public async Task a_caller_timeout_during_fsfreeze_thaws_the_guest()
    {
        var fake = new FakeLauncher();
        var clock = new SteppedClock();
        fake.Configure = v => v.Answer = async e =>
        {
            if (e.IsGuestBusy)
            {
                await e.StdoutAsync("0\n");
                await e.ExitAsync(0);
                return;
            }
            if (e.Request.User == ExecRequest.RootUser && e.Request.Argv.Contains("-f")
                && e.Request.Argv.Any(a => a.EndsWith(MicroVmBackend.Fsfreeze, StringComparison.Ordinal)))
            {
                // The freeze request arrives and is never answered: only a bound of the copy's can end it.
                await e.Vmm.Exited;
                return;
            }
            await FakeVmm.DefaultAnswer(e);
        };
        await using var rig = await VmRig.FakeAsync(fake, clock, freeBytes: _ => 100L << 30);
        var key = VmRig.NewKey(MachineKind.Person);
        (await rig.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);

        var taking = rig.Backend.Workspaces.SnapshotAsync(key, CheckpointId.ForTurn(Guid.NewGuid()),
            replace: false, keep: 0, maxAgeMinutes: 0, TimeSpan.FromSeconds(5), Ct);
        var advanced = TimeSpan.Zero;
        while (!taking.IsCompleted)
        {
            advanced += TimeSpan.FromSeconds(1);
            advanced.ShouldBeLessThan(TimeSpan.FromSeconds(30), "the copy never ended");
            clock.Advance(TimeSpan.FromSeconds(1));
            // Let the cancelled continuations run before the next step (the stepped clock itself waits for no one).
            await Task.Delay(TimeSpan.FromMilliseconds(20), Ct);
        }

        (await taking.WaitAsync(Bound, Ct)).Outcome.ShouldBe(SnapshotOutcome.TimedOut, "the caller's bound did not end the copy");
        var vmm = (FakeVmm)rig.Launcher.Spawns.Single().Vmm;
        vmm.Execs.Any(e => e.Request.Argv.Contains("-u")
                && e.Request.Argv.Any(a => a.EndsWith(MicroVmBackend.Fsfreeze, StringComparison.Ordinal)))
            .ShouldBeTrue("the guest was never thawed: a freeze request in flight may leave it frozen");
        (await rig.RunAsync(key, "echo ok > /workspace/ok && cat /workspace/ok").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited,
            "the machine was lost or left frozen");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// Row 1 (integration): an undo point taken while a command writes holds what was synced before it and what was written
    /// just before it — <c>late</c> is written, not synced, and only the freeze's <c>sync -f</c> puts it on the disk before
    /// the copy — and restored it boots with those files. The copy is the one primitive driven directly and held at its ready
    /// step, which the freeze completes before (the ordering itself is pinned by
    /// <see cref="VmCheckpointDecisionTests.a_running_disks_copy_waits_for_the_freeze"/>, not by a probe here). The disks are
    /// checked by the guest's own <c>e2fsck -n</c> (the host never parses a guest-written image), and the restored image is the
    /// undo point's bytes (a hash, not a parse).
    /// </summary>
    [Fact]
    public async Task a_checkpoint_taken_while_a_command_writes_restores_cleanly()
    {
        kvm.RequireOrSkip();
        var hold = new CopyHold();
        await using var rig = await VmRig.KvmAsync(kvm, hold, change: s => (s.CheckpointWaitSeconds, s.CheckpointSeconds, s.IdleSeconds) = (0, 120, 0));
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);
        (await rig.RunAsync(key, "echo synced > /workspace/synced && sync")).ExitCode.ShouldBe(0);
        // A writer busy for its own bounded while: the undo point is taken while it runs and holds the churn it synced.
        var writer = rig.RunAsync(key, """
            echo ready > /tmp/ready
            end=$((SECONDS+10))
            i=0
            while [ $SECONDS -lt $end ]; do i=$((i+1)); echo $i > /workspace/w.$((i % 32)); done
            echo wrote > /tmp/wrote
            """, seconds: 60);
        await UntilAsync(rig, key, "test -e /tmp/ready");
        // Written, not synced: only the freeze puts it on the disk before the copy.
        (await rig.RunAsync(key, "echo late > /workspace/late")).ExitCode.ShouldBe(0);
        var x = CheckpointId.ForTurn(Guid.NewGuid());

        // The one copy primitive directly (the daily-backup caller's shape), held at its ready step — which the freeze has
        // completed before — for as long as the row asks.
        hold.Arm(CopyStep.Ready);
        var taking = rig.Backend.Workspaces.SnapshotAsync(key, x, replace: false, keep: 0, maxAgeMinutes: 0, TimeSpan.FromSeconds(120), Ct);
        await hold.Reached.Task.WaitAsync(Bound, Ct);
        taking.IsCompleted.ShouldBeFalse("control: the held copy ended on its own");
        hold.Release();

        (await taking.WaitAsync(Bound, Ct)).Outcome.ShouldBe(SnapshotOutcome.Made);
        (await writer.WaitAsync(Bound, Ct)).ExitCode.ShouldBe(0, "the writer did not finish after the thaw");
        (await rig.RunAsync(key, "echo after > /workspace/after")).ExitCode.ShouldBe(0);
        var point = await VmCheckpointDecisionTests.HashAsync(VmCheckpointDecisionTests.Point(folders, x));

        (await rig.Runner.RestoreAsync(key, x, Ct)).ShouldBeTrue();
        // The restored image is the undo point's bytes, whole (a hash of bytes, never a host parse of a guest-written image).
        (await VmCheckpointDecisionTests.HashAsync(folders.WorkspaceImage)).ShouldBe(point, "the restored image is not the undo point's bytes");

        var fsck = await rig.RunAsync(key, Fsck, seconds: 120);
        fsck.ExitCode.ShouldBe(0, $"the restored workspace is not a clean file system:\n{fsck.Stdout}\n{fsck.Stderr}");
        fsck.Stdout.ShouldContain("fsck-rc=0 ", Case.Insensitive, $"the guest's fsck said no:\n{fsck.Stdout}\n{fsck.Stderr}");
        fsck.Stdout.ShouldContain("synced\nlate\nno-during\nno-after\n", Case.Insensitive,
            "the restored workspace is not the one at the undo point");

        (await rig.Machines.ReapIdleAsync(Ct)).ShouldBe(1, "control: the machine did not go to sleep");
        var clean = await rig.RunAsync(key, Fsck, seconds: 120);
        clean.ExitCode.ShouldBe(0, $"the restored workspace is not clean after its guest slept:\n{clean.Stdout}\n{clean.Stderr}");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>Row 2: a freeze that fails (the guest's root froze the workspace itself first) copies nothing; the command still runs.</summary>
    [Fact]
    public async Task a_failed_freeze_copies_nothing()
    {
        kvm.RequireOrSkip();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.CheckpointWaitSeconds = 0);
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);
        (await rig.RunAsync(key, "true")).ExitCode.ShouldBe(0);
        var freezer = rig.RunAsync(key,
            "sudo /usr/sbin/fsfreeze -f /workspace && : > /tmp/frozen; while [ ! -e /tmp/go ]; do sleep 0.1; done; sudo /usr/sbin/fsfreeze -u /workspace",
            seconds: 100);
        await UntilAsync(rig, key, "test -e /tmp/frozen");

        var taken = await rig.Runner.RunAsync(Spec(key, "echo ran") with { Checkpoint = CheckpointId.ForTurn(Guid.NewGuid()) }, Ct).WaitAsync(Bound, Ct);

        taken.Checkpoint.ShouldBe(CheckpointState.Failed, "an undo point was made of a workspace the copy did not freeze");
        taken.Stdout.ShouldBe("ran\n", "the command did not run");
        Directory.EnumerateFileSystemEntries(folders.Checkpoints).ShouldBeEmpty("something was copied");
        (await rig.RunAsync(key, ": > /tmp/go")).ExitCode.ShouldBe(0);
        (await freezer.WaitAsync(Bound, Ct)).ExitCode.ShouldBe(0, "control: the guest's own freeze was not thawed");
        (await rig.RunAsync(key, "echo ok > /workspace/ok && cat /workspace/ok")).Stdout.ShouldBe("ok\n");
        rig.Launcher.Spawns.Count.ShouldBe(1, "the machine was replaced");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// Row 3: a thaw that fails (the guest's root thawed the workspace under the copy, so the host's thaw finds it thawed) kills the
    /// VMM, so the guest is never left frozen; the copy is not kept, and the next command boots the machine and runs.
    /// </summary>
    [Fact]
    public async Task a_failed_thaw_never_leaves_the_machine_frozen()
    {
        kvm.RequireOrSkip();
        var hold = new CopyHold();
        await using var rig = await VmRig.KvmAsync(kvm, hold, change: s => s.CheckpointWaitSeconds = 0);
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);
        (await rig.RunAsync(key, "true")).ExitCode.ShouldBe(0);
        var first = rig.Launcher.Spawns[^1].Vmm;
        var thawer = rig.RunAsync(key, "until sudo /usr/sbin/fsfreeze -u /workspace 2>/dev/null; do sleep 0.1; done; echo thawed", seconds: 100);
        hold.Arm(CopyStep.Ready);

        var taking = rig.Runner.RunAsync(Spec(key, "echo ran") with { Checkpoint = CheckpointId.ForTurn(Guid.NewGuid()) }, Ct);
        await hold.Reached.Task.WaitAsync(Bound, Ct);
        (await thawer.WaitAsync(Bound, Ct)).Stdout.ShouldBe("thawed\n", "control: the guest did not thaw the workspace under the copy");
        hold.Release();
        var taken = await taking.WaitAsync(Bound, Ct);

        await first.Exited.WaitAsync(Bound, Ct);
        taken.Checkpoint.ShouldBe(CheckpointState.Failed, "a copy whose thaw failed was kept");
        taken.Stdout.ShouldBe("ran\n", "the next command did not run");
        rig.Launcher.Spawns.Count.ShouldBe(2, "the next command did not boot the machine again");
        Directory.EnumerateFileSystemEntries(folders.Checkpoints).ShouldBeEmpty("the copy whose thaw failed was kept");
        rig.Log.Lines.ShouldContain(l => l.Text.Contains("could not be thawed", StringComparison.Ordinal) && l.Text.Contains(key, StringComparison.Ordinal));
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// Row 6: a workspace image whose superblock is zeroed makes the guest say it cannot mount it: the command's error, with the
    /// sentence, never a heal (the layer keeps its inode); restoring an undo point, as the sentence says, gives the workspace back.
    /// </summary>
    [Fact]
    public async Task an_unmountable_workspace_says_so_and_keeps_the_layer()
    {
        kvm.RequireOrSkip();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.IdleSeconds = 0);
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);
        (await rig.RunAsync(key, "echo before > /workspace/f")).ExitCode.ShouldBe(0);
        var x = CheckpointId.ForTurn(Guid.NewGuid());
        (await rig.Runner.RunAsync(Spec(key) with { Checkpoint = x }, Ct).WaitAsync(Bound, Ct)).Checkpoint.ShouldBe(CheckpointState.Created);
        (await rig.Machines.ReapIdleAsync(Ct)).ShouldBe(1, "control: the machine did not go to sleep");
        var layer = await VmCheckpointDecisionTests.InodeAsync(folders.LayerImage);
        await using (var image = new FileStream(folders.WorkspaceImage, FileMode.Open, FileAccess.Write))
        {
            image.Position = 1024;
            await image.WriteAsync(new byte[1024], Ct);
        }
        var spawned = rig.Launcher.Spawns.Count;

        (await Should.ThrowAsync<InvalidOperationException>(() => rig.RunAsync(key, "true").WaitAsync(Bound, Ct))).Message.ShouldBe(MicroVmBackend.Unmountable);

        rig.Launcher.Spawns.Count.ShouldBe(spawned + 1, "a guest that could not mount its workspace was healed");
        (await VmCheckpointDecisionTests.InodeAsync(folders.LayerImage)).ShouldBe(layer, "a workspace that could not be mounted cost the machine its layer");
        (await rig.Runner.RestoreAsync(key, x, Ct)).ShouldBeTrue();
        (await rig.RunAsync(key, "cat /workspace/f")).Stdout.ShouldBe("before\n", "the undo point did not give the workspace back");
        (await VmCheckpointDecisionTests.InodeAsync(folders.LayerImage)).ShouldBe(layer, "the restore cost the machine its layer");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// Row 7: a sleep of a machine whose workspace is frozen ends within the 5 s grace and its reap, and the next command boots it. On this
    /// guest kernel a frozen workspace does not hang guest-sleep (its fstrim and sync return, and the guest powers off by itself), so the
    /// guest's root also masks <c>/proc/sysrq-trigger</c>: the guest cannot power off, and only the backend's kill can end the sleep.
    /// </summary>
    [Fact]
    public async Task sleep_on_a_frozen_filesystem_ends_in_5_s()
    {
        kvm.RequireOrSkip();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.IdleSeconds = 0);
        var key = VmRig.NewKey(MachineKind.Person);
        (await rig.RunAsync(key, "sudo /usr/bin/mount --bind /dev/null /proc/sysrq-trigger && sudo /usr/sbin/fsfreeze -f /workspace"))
            .ExitCode.ShouldBe(0, "control: the workspace was not frozen, or the power-off not masked");
        var first = rig.Launcher.Spawns[^1].Vmm;

        var clock = Stopwatch.StartNew();
        var slept = await rig.Machines.ReapIdleAsync(Ct).WaitAsync(Bound, Ct);
        var took = clock.Elapsed;

        slept.ShouldBe(1, "the frozen machine did not go to sleep");
        first.Exited.IsCompleted.ShouldBeTrue("the frozen machine's VMM is still running");
        took.ShouldBeLessThan(MicroVmBackend.SleepGrace + TimeSpan.FromSeconds(3), "the sleep of a frozen machine outlasted its grace");
        took.ShouldBeGreaterThanOrEqualTo(MicroVmBackend.SleepGrace - TimeSpan.FromSeconds(1), "control: the guest ended its own sleep, so the kill was never needed");
        rig.Log.Lines.ShouldContain(l => l.Text.Contains(key, StringComparison.Ordinal) && l.Text.Contains("ended: Requested", StringComparison.Ordinal),
            "the kill was not the backend's own (asked for)");
        (await rig.RunAsync(key, "echo again > /workspace/again && cat /workspace/again")).Stdout.ShouldBe("again\n", "the next command did not run");
        rig.Launcher.Spawns.Count.ShouldBe(2);
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>
    /// Row 9: a copy that fails (its undo points' folder is a small, full test disk) and, separately, one that outlasts its bound (a hold)
    /// both thaw the guest (a write succeeds right after) and leave no <c>.partial</c>; the machine is not replaced.
    /// </summary>
    [Fact]
    public async Task a_failed_or_timed_out_copy_thaws()
    {
        kvm.RequireOrSkip();
        foreach (var tool in new[] { "/usr/bin/fuse2fs", "/usr/bin/fusermount" })
            File.Exists(tool).ShouldBeTrue($"precondition: {tool} makes the full test disk");
        var own = Path.Combine(Path.GetDirectoryName(kvm.VmDirectory)!, "t10-full-" + Guid.NewGuid().ToString("N")[..8]);
        var disk = Path.Combine(own, "full.img");
        var mount = Path.Combine(own, "mnt");
        Directory.CreateDirectory(mount);
        var mounted = false;
        var hold = new CopyHold();
        await using var rig = await VmRig.KvmAsync(kvm, hold, change: s => (s.CheckpointWaitSeconds, s.CheckpointSeconds) = (0, 3));
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);
        try
        {
            await using (var file = new FileStream(disk, FileMode.CreateNew)) file.SetLength(16 << 20);
            (await Run.Async("/usr/sbin/mkfs.ext4", ["-q", "-F", disk], TimeSpan.FromSeconds(30))).ShouldSucceed("mkfs.ext4 of the test disk");
            (await Run.Async("/usr/bin/fuse2fs", ["-o", "fakeroot", disk, mount], TimeSpan.FromSeconds(30))).ShouldSucceed("fuse2fs");
            mounted = true;
            (await rig.RunAsync(key, "head -c 40M /dev/urandom > /workspace/big && sync")).ExitCode.ShouldBe(0);
            Directory.Delete(folders.Checkpoints);
            File.CreateSymbolicLink(folders.Checkpoints, mount);

            // A copy that fails: 40 MB of workspace on a 16 MB disk.
            var full = await rig.Runner.RunAsync(Spec(key, "echo ok > /workspace/a && cat /workspace/a", 60) with { Checkpoint = CheckpointId.ForTurn(Guid.NewGuid()) }, Ct)
                .WaitAsync(Bound, Ct);
            full.Checkpoint.ShouldBe(CheckpointState.Failed, "control: the copy to a full disk did not fail");
            full.Stdout.ShouldBe("ok\n", "the guest was not thawed after a failed copy");
            rig.Log.Lines.ShouldContain(l => l.Text.Contains("failed: CopyFailedException", StringComparison.Ordinal), "control: the copy itself failed");
            Directory.EnumerateFiles(mount, "*.partial").ShouldBeEmpty("a failed copy left its .partial");

            // A copy that outlasts its bound (3 s): held before it starts.
            File.Delete(folders.Checkpoints);
            Directory.CreateDirectory(folders.Checkpoints);
            hold.Arm(CopyStep.Ready);
            var late = await rig.Runner.RunAsync(Spec(key, "echo ok > /workspace/b && cat /workspace/b", 60) with { Checkpoint = CheckpointId.ForTurn(Guid.NewGuid()) }, Ct)
                .WaitAsync(Bound, Ct);
            hold.Reached.Task.IsCompleted.ShouldBeTrue("control: the copy was not held");
            late.Checkpoint.ShouldBe(CheckpointState.Failed, "a copy past its bound was kept");
            late.Stdout.ShouldBe("ok\n", "the guest was not thawed after a copy that ran out of time");
            rig.Log.Lines.ShouldContain(l => l.Text.Contains("ran out of time", StringComparison.Ordinal), "control: the copy did not run out of time");
            Directory.EnumerateFileSystemEntries(folders.Checkpoints).ShouldBeEmpty("a copy past its bound left something");
            rig.Launcher.Spawns.Count.ShouldBe(1, "the machine was replaced");
            rig.Audit().ShouldBeEmpty();
        }
        finally
        {
            hold.Release();
            if (new FileInfo(folders.Checkpoints).LinkTarget is not null) File.Delete(folders.Checkpoints);
            if (mounted) await Run.Async("/usr/bin/fusermount", ["-u", mount], TimeSpan.FromSeconds(30));
            Directory.Delete(own, recursive: true);
        }
    }

    /// <summary>
    /// Row 10: while a frozen copy runs (a hold keeps it; the daily-backup caller's own shape — the copy primitive directly, no
    /// checkpoint exclusive holding commands out), a command that must wake the sleeping machine waits on the key's machine gate and
    /// runs after the copy, and one with a shorter budget ends NotStarted; neither reaches a machine the copy is changing, so nothing
    /// is unanswered, nothing is removed, and the layer keeps its inode. The copy of a machine the lock let no one wake is the one it
    /// slept with.
    /// </summary>
    [Fact]
    public async Task a_command_during_a_frozen_copy_waits_and_never_heals()
    {
        kvm.RequireOrSkip();
        var hold = new CopyHold();
        await using var rig = await VmRig.KvmAsync(kvm, hold, change: s => (s.CheckpointSeconds, s.IdleSeconds) = (60, 0));
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);
        (await rig.RunAsync(key, "true")).ExitCode.ShouldBe(0);
        var layer = await VmCheckpointDecisionTests.InodeAsync(folders.LayerImage);
        (await rig.Machines.ReapIdleAsync(Ct)).ShouldBe(1, "control: the machine did not go to sleep");

        // The daily backup's shape (T13 reuses the one primitive): the copy itself, no checkpoint exclusive around it.
        var x = CheckpointId.ForTurn(Guid.NewGuid());
        hold.Arm(CopyStep.Ready);
        var taking = rig.Backend.Workspaces.SnapshotAsync(key, x,
            replace: false, keep: 0, maxAgeMinutes: 0, TimeSpan.FromSeconds(120), Ct);
        await hold.Reached.Task.WaitAsync(Bound, Ct);

        var waiting = rig.RunAsync(key, "echo c > /workspace/c && cat /workspace/c", seconds: 60);
        var hurried = await rig.RunAsync(key, "echo d", seconds: 3).WaitAsync(Bound, Ct);
        hurried.End.ShouldBe(RunEnd.NotStarted, "a command with a shorter budget than the copy was not left unstarted");
        waiting.IsCompleted.ShouldBeFalse("a command ran during the frozen copy");
        hold.Release();

        (await taking.WaitAsync(Bound, Ct)).Outcome.ShouldBe(SnapshotOutcome.Made);
        var waited = await waiting.WaitAsync(Bound, Ct);
        waited.Stdout.ShouldBe("c\n", "the waiting command did not run after the copy");
        File.Exists(VmCheckpointDecisionTests.Point(folders, x)).ShouldBeTrue("the copy was not kept");
        (await VmCheckpointDecisionTests.InodeAsync(folders.LayerImage)).ShouldBe(layer, "the machine's layer was replaced");
        rig.Launcher.Spawns.Count.ShouldBe(2, "more than the boot and the one wake happened");
        rig.Log.Lines.ShouldNotContain(l => l.Text.Contains("got no answer", StringComparison.Ordinal) || l.Text.Contains("outlived its timeout", StringComparison.Ordinal)
            || l.Text.Contains("did not stop", StringComparison.Ordinal) || l.Text.Contains("Removing the container", StringComparison.Ordinal));
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>The guest's own check of its workspace disk: unmount, <c>e2fsck -fn</c>, mount again, then show what the row expects
    /// in the workspace. The host never mounts or checks an image a guest wrote.</summary>
    /// <summary>
    /// Undo, then the next turn: the manifest the route reads (<see cref="ManifestArgv"/>, the same command the API runs)
    /// after a restore is the restored workspace's — the undo point's content and the manifest agree, entry for entry — and
    /// the turn after that settles on the restored base: its own change shows, nothing of the undone turn lingers.
    /// </summary>
    [Fact]
    public async Task undo_then_the_next_turns_manifest_agrees_with_the_restored_workspace()
    {
        kvm.RequireOrSkip();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => s.IdleSeconds = 0);
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);
        (await rig.RunAsync(key, "echo keep > /workspace/keep && echo drop > /workspace/drop")).ExitCode.ShouldBe(0);
        var x = CheckpointId.ForTurn(Guid.NewGuid());
        (await rig.Runner.RunAsync(Spec(key) with { Checkpoint = x }, Ct).WaitAsync(Bound, Ct)).Checkpoint.ShouldBe(CheckpointState.Created);

        var before = await ManifestAsync(rig, key);
        (await rig.RunAsync(key, "rm /workspace/drop && echo new > /workspace/new")).ExitCode.ShouldBe(0);
        var after = await ManifestAsync(rig, key);
        after.Entries.Select(e => e.Path).ShouldNotBe(before.Entries.Select(e => e.Path), "control: the turn changed the workspace");

        (await rig.Runner.RestoreAsync(key, x, Ct)).ShouldBeTrue();
        var restored = await ManifestAsync(rig, key);
        restored.Entries.ShouldBe(before.Entries, "the restored workspace's manifest is not the undo point's");

        (await rig.RunAsync(key, "echo changed > /workspace/keep")).ExitCode.ShouldBe(0);
        var next = await ManifestAsync(rig, key);
        var changed = next.Entries.Single(e => e.Path == "keep");
        changed.Size.ShouldBe(8, "the next turn's change to the restored file is not in its manifest");
        next.Entries.Where(e => e.Path != "keep").ShouldBe(before.Entries.Where(e => e.Path != "keep"),
            "the next turn's manifest is not the restored tree plus its own change");
        rig.Audit().ShouldBeEmpty();
    }

    /// <summary>The manifest the route reads, as the API reads it (<see cref="ManifestArgv"/>).</summary>
    private static async Task<WorkspaceManifest> ManifestAsync(VmRig rig, string key)
    {
        var result = await rig.Runner.RunAsync(new RunSpec(key, ManifestArgv.For(), null, TimeSpan.FromSeconds(30), SandboxLimits.MaxOutputBytes, null), Ct)
            .WaitAsync(Bound, Ct);
        var manifest = ManifestArgv.Read(result);
        manifest.ShouldNotBeNull("the manifest command did not answer");
        return manifest!;
    }

    /// <summary>The guest's own check of its workspace disk: <c>e2fsck -fn</c> on <c>/dev/vdb</c> (read-only: it answers clean or
    /// not on a quiet filesystem), then show what the row expects in the workspace. The host never mounts or checks an image a
    /// guest wrote.</summary>
    private const string Fsck =
        "out=$(sudo /usr/sbin/e2fsck -fn /dev/vdb 2>&1); rc=$?; echo \"fsck-rc=$rc out=[$out]\"; "
        + "cat /workspace/synced /workspace/late; test ! -e /workspace/during && echo no-during; test ! -e /workspace/after && echo no-after";

    private static RunSpec Spec(string key, string command = "true", int seconds = 60) =>
        new(key, ["bash", "--noprofile", "--norc", "-c", command], null, TimeSpan.FromSeconds(seconds), 1_000_000, null);

    /// <summary>Runs a probe in the machine until it exits 0.</summary>
    private static async Task UntilAsync(VmRig rig, string key, string probe)
    {
        var until = Stopwatch.StartNew();
        while ((await rig.RunAsync(key, probe)).ExitCode != 0)
        {
            until.Elapsed.ShouldBeLessThan(Bound, $"control: {probe} never held");
            await Task.Delay(100, Ct);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}
