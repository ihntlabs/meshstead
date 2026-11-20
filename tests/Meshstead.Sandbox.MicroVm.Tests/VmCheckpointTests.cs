using System.Diagnostics;
using System.Security.Cryptography;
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
/// Undo on microVMs where no guest is needed to show it (the plan's T10 rows 4, 5 and 8, and a restore whose copy fails), on stand-in
/// VMMs (<see cref="FakeLauncher"/>) with the product's own images, copies and renames: these run everywhere.
/// </summary>
public sealed class VmCheckpointDecisionTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Row 4: the service stopped at each step of a restore (after its "before undo" copy, after the copy, after its fsync, after the
    /// rename) leaves a <c>workspace.img</c> that is the old one or the new one, whole; the next start sweeps every <c>.partial</c>, and the
    /// workspace's next command runs.
    /// </summary>
    [Theory]
    [InlineData("after the before-undo copy")]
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
                    case "after the before-undo copy": hold.ArmBeforeRestore(); break;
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
                if (step is "after the copy" or "after the fsync")
                    File.Exists(folders.WorkspaceImage + ".partial").ShouldBeTrue("control: the restore's copy is cut short at this step");
            }

            await using var second = await VmRig.FakeAsync(Idle(new FakeLauncher()), new SteppedClock(), egressFolder: egress, prefix: prefix, freeBytes: Plenty);
            Directory.EnumerateFiles(folders.Root, "*.partial", SearchOption.AllDirectories).ShouldBeEmpty("the next start left a copy that was cut short");
            (await HashAsync(folders.WorkspaceImage)).ShouldBe(step == "after the rename" ? restored : old, "the next start changed the workspace");
            File.Exists(Point(folders, x)).ShouldBeTrue("the undo point went");
            (await second.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited, "the workspace's next command did not run");
            second.Audit().ShouldBeEmpty();
        }
        finally
        {
            if (Directory.Exists(egress)) Directory.Delete(egress, recursive: true);
        }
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
    /// Row 1: an undo point taken while a command writes holds what was synced before it and what was written just before it (the
    /// freeze writes it out), is a clean file system by itself, and restored, boots with those files.
    /// </summary>
    [Fact]
    public async Task a_checkpoint_taken_while_a_command_writes_restores_cleanly()
    {
        kvm.RequireOrSkip();
        await using var rig = await VmRig.KvmAsync(kvm, change: s => (s.CheckpointWaitSeconds, s.IdleSeconds) = (0, 0));
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);
        (await rig.RunAsync(key, "echo synced > /workspace/synced && sync")).ExitCode.ShouldBe(0);
        var writer = rig.RunAsync(key, "end=$((SECONDS+6)); i=0; while [ $SECONDS -lt $end ]; do i=$((i+1)); echo $i > /workspace/w.$((i % 64)); done", seconds: 60);
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        // Written, not synced: only the freeze puts it on the disk before the copy.
        (await rig.RunAsync(key, "echo late > /workspace/late")).ExitCode.ShouldBe(0);
        var x = CheckpointId.ForTurn(Guid.NewGuid());

        var taken = await rig.Runner.RunAsync(Spec(key) with { Checkpoint = x }, Ct).WaitAsync(Bound, Ct);

        taken.Checkpoint.ShouldBe(CheckpointState.CreatedWhileBusy, "control: the undo point was not taken while the writer ran");
        (await writer.WaitAsync(Bound, Ct)).ExitCode.ShouldBe(0, "the writer did not finish after the copy");
        var check = await Run.Async("/usr/sbin/e2fsck", ["-fn", VmCheckpointDecisionTests.Point(folders, x)], TimeSpan.FromSeconds(120));
        check.Exit.ShouldBe(0, $"the undo point is not a clean file system:\n{check.Stdout}\n{check.Stderr}");

        (await rig.RunAsync(key, "rm -f /workspace/synced /workspace/late && echo after > /workspace/after")).ExitCode.ShouldBe(0);
        (await rig.Runner.RestoreAsync(key, x, Ct)).ShouldBeTrue();
        var after = await rig.RunAsync(key, "cat /workspace/synced /workspace/late; test -e /workspace/after || echo no-after");
        after.Stdout.ShouldBe("synced\nlate\nno-after\n", "the restored workspace is not the one at the undo point");

        (await rig.Machines.ReapIdleAsync(Ct)).ShouldBe(1, "control: the machine did not go to sleep");
        var clean = await Run.Async("/usr/sbin/e2fsck", ["-fn", folders.WorkspaceImage], TimeSpan.FromSeconds(120));
        clean.Exit.ShouldBe(0, $"the restored workspace is not clean after its guest slept:\n{clean.Stdout}\n{clean.Stderr}");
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
    /// Row 10: while a frozen copy runs (a hold keeps it), a command waits and runs after the thaw, and one with a shorter budget ends
    /// NotStarted; neither reaches the frozen guest, so nothing is unanswered, nothing is removed, and the layer keeps its inode.
    /// </summary>
    [Fact]
    public async Task a_command_during_a_frozen_copy_waits_and_never_heals()
    {
        kvm.RequireOrSkip();
        var hold = new CopyHold();
        await using var rig = await VmRig.KvmAsync(kvm, hold, change: s => s.CheckpointSeconds = 60);
        var key = VmRig.NewKey(MachineKind.Person);
        var folders = rig.Folders(key);
        (await rig.RunAsync(key, "true")).ExitCode.ShouldBe(0);
        var layer = await VmCheckpointDecisionTests.InodeAsync(folders.LayerImage);
        hold.Arm(CopyStep.Ready);

        var taking = rig.Runner.RunAsync(Spec(key, "echo taken", 120) with { Checkpoint = CheckpointId.ForTurn(Guid.NewGuid()) }, Ct);
        await hold.Reached.Task.WaitAsync(Bound, Ct);
        var waiting = rig.RunAsync(key, "echo c > /workspace/c && cat /workspace/c", seconds: 60);
        var hurried = await rig.RunAsync(key, "echo d", seconds: 3).WaitAsync(Bound, Ct);
        hurried.End.ShouldBe(RunEnd.NotStarted, "a command with a shorter budget than the copy was not left unstarted");
        waiting.IsCompleted.ShouldBeFalse("a command ran during the frozen copy");
        hold.Release();

        (await taking.WaitAsync(Bound, Ct)).Checkpoint.ShouldBe(CheckpointState.Created);
        var waited = await waiting.WaitAsync(Bound, Ct);
        waited.Stdout.ShouldBe("c\n", "the waiting command did not run after the copy");
        (await VmCheckpointDecisionTests.InodeAsync(folders.LayerImage)).ShouldBe(layer, "the machine's layer was replaced");
        rig.Launcher.Spawns.Count.ShouldBe(1, "the machine was replaced or woken");
        rig.Log.Lines.ShouldNotContain(l => l.Text.Contains("got no answer", StringComparison.Ordinal) || l.Text.Contains("outlived its timeout", StringComparison.Ordinal)
            || l.Text.Contains("did not stop", StringComparison.Ordinal) || l.Text.Contains("Removing the container", StringComparison.Ordinal));
        rig.Audit().ShouldBeEmpty();
    }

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
