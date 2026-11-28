using System.Text.Json;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.MicroVm;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>
/// The nightly workspace backups (T13, plan 2026-11-28) on the fake guest: what a night writes, when it links instead of copying,
/// what it skips, what it prunes, and that nothing waits on its compression. The compressor is a copy (the production zstd is
/// checked at deploy); the frozen copy itself is undo's, covered by VmCheckpointTests.
/// </summary>
public sealed class WorkspaceBackupsTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private static readonly DateOnly Tonight = new(2026, 11, 28);

    private static long Plenty(string _) => 100L << 30;

    /// <summary>A copy as the archive, written to a new file and renamed into place, as the production compressor does (a new inode).</summary>
    private static Task<bool> CopyCompress(string source, string archive, CancellationToken ct)
    {
        File.Copy(source, archive + ".partial", overwrite: true);
        File.Move(archive + ".partial", archive, overwrite: true);
        return Task.FromResult(true);
    }

    private static FakeLauncher Idle(FakeLauncher fake, Func<FakeExec, bool>? fails = null)
    {
        fake.Configure = v => v.Answer = async e =>
        {
            if (fails?.Invoke(e) == true)
            {
                await e.ExitAsync(1);
                return;
            }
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

    private static WorkspaceBackups Backups(VmRig rig, TimeProvider clock, Func<string, long>? free = null,
        Func<string, string, CancellationToken, Task<bool>>? compress = null)
    {
        var backups = new WorkspaceBackups(rig.Settings, (VmWorkspaceStore)rig.Backend.Workspaces, rig.VmDirectory, clock, free ?? Plenty,
            compress ?? CopyCompress, NullLogger.Instance);
        backups.Start();
        return backups;
    }

    private static async Task<string> MachineAsync(VmRig rig, MachineKind kind)
    {
        var key = VmRig.NewKey(kind);
        (await rig.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);
        return key;
    }

    private static async Task SleepAllAsync(VmRig rig, SteppedClock clock)
    {
        clock.Advance(TimeSpan.FromSeconds(rig.Settings.IdleSeconds + 1));
        await rig.Machines.ReapIdleAsync(Ct).WaitAsync(Bound, Ct);
    }

    private static string NightFolder(WorkspaceBackups b, DateOnly night) => Path.Combine(b.Directory, night.ToString("yyyy-MM-dd"));

    private static string Archive(VmRig rig, WorkspaceBackups b, DateOnly night, string key) =>
        Path.Combine(NightFolder(b, night), MachineFolders.Id16Of(rig.Settings.Prefix, key) + WorkspaceBackups.ArchiveSuffix);

    private static List<(string Key, string Outcome)> Entries(WorkspaceBackups b, DateOnly night)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(NightFolder(b, night), WorkspaceBackups.ManifestName)));
        return [.. json.RootElement.GetProperty("entries").EnumerateArray().Select(e => (e.GetProperty("key").GetString()!, e.GetProperty("outcome").GetString()!))];
    }

    [Fact]
    public async Task A_night_copies_every_kept_workspace_and_writes_its_manifest_last()
    {
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(Idle(new FakeLauncher()), clock, freeBytes: Plenty);
        var person = await MachineAsync(rig, MachineKind.Person);
        var room = await MachineAsync(rig, MachineKind.Room);
        var backups = Backups(rig, clock);

        var night = await backups.RunNightAsync(Tonight, Ct);

        night.Copied.ShouldBe(2);
        Entries(backups, Tonight).OrderBy(e => e.Key).ShouldBe(new[] { (person, "copied"), (room, "copied") }.OrderBy(e => e.Item1));
        foreach (var key in new[] { person, room })
        {
            (await VmCheckpointDecisionTests.HashAsync(Archive(rig, backups, Tonight, key))).ShouldBe(await VmCheckpointDecisionTests.HashAsync(rig.Folders(key).WorkspaceImage));
            File.Exists(Path.Combine(rig.Folders(key).Host, VmWorkspaceStore.BackupCopyName)).ShouldBeFalse();
        }
        Directory.EnumerateFileSystemEntries(Path.Combine(backups.Directory, WorkspaceBackups.StagingName)).ShouldBeEmpty();
        backups.Last.ShouldBe(night);
        File.ReadAllText(Path.Combine(NightFolder(backups, Tonight), WorkspaceBackups.ManifestName)).ShouldNotContain("Chat");
    }

    [Fact]
    public async Task An_unchanged_workspace_is_a_hard_link_to_the_previous_night()
    {
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(Idle(new FakeLauncher()), clock, freeBytes: Plenty);
        var still = await MachineAsync(rig, MachineKind.Person);
        var written = await MachineAsync(rig, MachineKind.Person);
        await SleepAllAsync(rig, clock);
        var backups = Backups(rig, clock);
        await backups.RunNightAsync(Tonight.AddDays(-1), Ct);
        await VmCheckpointDecisionTests.MarkAsync(rig.Folders(written).WorkspaceImage, "changed");

        await backups.RunNightAsync(Tonight, Ct);

        Entries(backups, Tonight).ShouldContain((still, "unchanged"));
        Entries(backups, Tonight).ShouldContain((written, "copied"));
        (await VmCheckpointDecisionTests.InodeAsync(Archive(rig, backups, Tonight, still))).Split(' ')[0]
            .ShouldBe((await VmCheckpointDecisionTests.InodeAsync(Archive(rig, backups, Tonight.AddDays(-1), still))).Split(' ')[0]);
        (await VmCheckpointDecisionTests.HashAsync(Archive(rig, backups, Tonight, written))).ShouldBe(await VmCheckpointDecisionTests.HashAsync(rig.Folders(written).WorkspaceImage));
    }

    [Fact]
    public async Task A_finished_night_is_never_run_again()
    {
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(Idle(new FakeLauncher()), clock, freeBytes: Plenty);
        var key = await MachineAsync(rig, MachineKind.Person);
        var backups = Backups(rig, clock);
        var first = await backups.RunNightAsync(Tonight, Ct);
        var inode = await VmCheckpointDecisionTests.InodeAsync(Archive(rig, backups, Tonight, key));
        clock.Advance(TimeSpan.FromHours(2));

        var again = await backups.RunNightAsync(Tonight, Ct);

        again.ShouldBe(first, "a finished night is kept as it is (an hour moved later the same day must not rewrite it)");
        (await VmCheckpointDecisionTests.InodeAsync(Archive(rig, backups, Tonight, key))).ShouldBe(inode);
    }

    [Fact]
    public async Task A_running_machine_is_never_linked()
    {
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(Idle(new FakeLauncher()), clock, freeBytes: Plenty);
        var key = await MachineAsync(rig, MachineKind.Person);
        var backups = Backups(rig, clock);
        await backups.RunNightAsync(Tonight.AddDays(-1), Ct);

        await backups.RunNightAsync(Tonight, Ct);

        Entries(backups, Tonight).ShouldBe([(key, "copied")], "an awake machine's host image can lag its writes");
    }

    [Fact]
    public async Task A_failing_copy_is_recorded_and_the_others_go_on()
    {
        var clock = new SteppedClock();
        string? failing = null;
        var fake = Idle(new FakeLauncher(), e => failing is not null && e.Vmm.Spec.Folders.Id16 == failing
            && e.Request.Argv.Any(a => a.Contains("fsfreeze", StringComparison.Ordinal)));
        await using var rig = await VmRig.FakeAsync(fake, clock, freeBytes: Plenty);
        var bad = await MachineAsync(rig, MachineKind.Person);
        var good = await MachineAsync(rig, MachineKind.Person);
        failing = MachineFolders.Id16Of(rig.Settings.Prefix, bad);
        var backups = Backups(rig, clock);

        var night = await backups.RunNightAsync(Tonight, Ct);

        (night.Copied, night.Failed).ShouldBe((1, 1));
        Entries(backups, Tonight).ShouldContain((bad, "failed"));
        Entries(backups, Tonight).ShouldContain((good, "copied"));
        File.Exists(Archive(rig, backups, Tonight, bad)).ShouldBeFalse();
        Directory.EnumerateFiles(rig.VmDirectory, "*.partial", SearchOption.AllDirectories).ShouldBeEmpty();
    }

    [Fact]
    public async Task Too_little_room_skips_the_key()
    {
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(Idle(new FakeLauncher()), clock, freeBytes: Plenty);
        var key = await MachineAsync(rig, MachineKind.Person);
        var backups = Backups(rig, clock, free: _ => 1L << 30);

        var night = await backups.RunNightAsync(Tonight, Ct);

        night.Skipped.ShouldBe(1);
        Entries(backups, Tonight).ShouldBe([(key, "skipped")]);
        File.Exists(Archive(rig, backups, Tonight, key)).ShouldBeFalse();
    }

    [Fact]
    public async Task Old_nights_go_and_unfinished_ones_are_not_counted()
    {
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(Idle(new FakeLauncher()), clock, freeBytes: Plenty, change: s => s.BackupDays = 2);
        var key = await MachineAsync(rig, MachineKind.Person);
        var backups = Backups(rig, clock);
        for (var d = 4; d >= 1; d--) await backups.RunNightAsync(Tonight.AddDays(-d), Ct);
        var unfinished = NightFolder(backups, Tonight.AddDays(-5));
        Directory.CreateDirectory(unfinished);
        File.WriteAllText(Path.Combine(backups.Directory, WorkspaceBackups.StagingName, "left.img"), "x");
        File.WriteAllText(Path.Combine(rig.Folders(key).Host, VmWorkspaceStore.BackupCopyName), "x");
        backups = Backups(rig, clock);
        ((VmWorkspaceStore)rig.Backend.Workspaces).SweepUnfinishedCopies();

        await backups.RunNightAsync(Tonight, Ct);

        Directory.EnumerateDirectories(backups.Directory).Select(Path.GetFileName).Where(n => n != WorkspaceBackups.StagingName).Order()
            .ShouldBe([Tonight.AddDays(-1).ToString("yyyy-MM-dd"), Tonight.ToString("yyyy-MM-dd")]);
        Directory.EnumerateFileSystemEntries(Path.Combine(backups.Directory, WorkspaceBackups.StagingName)).ShouldBeEmpty();
        File.Exists(Path.Combine(rig.Folders(key).Host, VmWorkspaceStore.BackupCopyName)).ShouldBeFalse();
        backups.Last!.Night.ShouldBe(Tonight);
    }

    [Fact]
    public async Task The_newest_archive_of_a_key_is_never_pruned()
    {
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(Idle(new FakeLauncher()), clock, freeBytes: Plenty, change: s => s.BackupDays = 1);
        var key = await MachineAsync(rig, MachineKind.Person);
        await Backups(rig, clock).RunNightAsync(Tonight.AddDays(-3), Ct);

        var full = Backups(rig, clock, free: _ => 0);
        await full.RunNightAsync(Tonight, Ct);

        Entries(full, Tonight).ShouldBe([(key, "skipped")]);
        File.Exists(Archive(rig, full, Tonight.AddDays(-3), key)).ShouldBeTrue("a run of skipped nights must not age out the last good copy");
    }

    [Fact]
    public async Task A_delete_during_compression_does_not_wait()
    {
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(Idle(new FakeLauncher()), clock, freeBytes: Plenty);
        var key = await MachineAsync(rig, MachineKind.Person);
        var compressing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backups = Backups(rig, clock, compress: async (source, archive, ct) =>
        {
            compressing.TrySetResult();
            await release.Task.WaitAsync(ct);
            return await CopyCompress(source, archive, ct);
        });

        var night = backups.RunNightAsync(Tonight, Ct);
        await compressing.Task.WaitAsync(Bound, Ct);
        File.Exists(Path.Combine(NightFolder(backups, Tonight), WorkspaceBackups.ManifestName)).ShouldBeFalse("the manifest was written before the night ended");
        await rig.Runner.DeleteWorkspaceAsync(key, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Directory.Exists(rig.Folders(key).Root).ShouldBeFalse("the delete finished while the night was still compressing");
        release.TrySetResult();

        (await night.WaitAsync(Bound, Ct)).Copied.ShouldBe(1);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}

/// <summary>
/// A night on a real microVM (KVM): a running machine's workspace is backed up frozen, the copy holds what the guest wrote and
/// synced, and the same machine (its VMM not replaced) writes again right after, so it was thawed.
/// </summary>
[Collection("kvm")]
public sealed class WorkspaceBackupsKvmTests(KvmFixture kvm)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(180);

    [Fact]
    public async Task a_running_machine_is_backed_up_and_keeps_working()
    {
        kvm.RequireOrSkip();
        await using var rig = await VmRig.KvmAsync(kvm);
        var key = VmRig.NewKey(MachineKind.Person);
        (await rig.RunAsync(key, "echo backed-up > /workspace/marker && sync").WaitAsync(Bound, Ct)).ExitCode.ShouldBe(0);
        var spawns = rig.Launcher.Spawns.Count;
        var vmm = rig.Launcher.Spawns[^1].Vmm;
        var backups = new WorkspaceBackups(rig.Settings, (VmWorkspaceStore)rig.Backend.Workspaces, rig.VmDirectory, TimeProvider.System,
            _ => 100L << 30, (source, archive, ct) => { File.Copy(source, archive, overwrite: true); return Task.FromResult(true); },
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        // The kit's VM folder outlives a run: an earlier run's finished night would (rightly) not be run again.
        if (Directory.Exists(backups.Directory)) Directory.Delete(backups.Directory, recursive: true);
        backups.Start();

        (await backups.RunNightAsync(new DateOnly(2026, 11, 28), Ct).WaitAsync(Bound, Ct)).Copied.ShouldBe(1);

        var archive = Path.Combine(backups.Directory, "2026-11-28", MachineFolders.Id16Of(rig.Settings.Prefix, key) + WorkspaceBackups.ArchiveSuffix);
        var cat = await Run.Async(KvmFixture.Debugfs, ["-R", "cat /marker", archive], TimeSpan.FromSeconds(30));
        cat.Stdout.ShouldContain("backed-up", Case.Sensitive, cat.Stderr);
        var after = await rig.RunAsync(key, "echo after > /workspace/after && cat /workspace/after").WaitAsync(Bound, Ct);
        after.ExitCode.ShouldBe(0, after.Stderr);
        after.Stdout.ShouldBe("after\n");
        rig.Launcher.Spawns.Count.ShouldBe(spawns, "the machine was replaced, not thawed");
        vmm.Exited.IsCompleted.ShouldBeFalse();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}

/// <summary>What the sandbox's status says about the nightly backups (T13, Task 2), through the real microVM runner.</summary>
public sealed class WorkspaceBackupsStatusTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task The_status_carries_the_last_night_and_warns_on_skips_and_failures()
    {
        var clock = new SteppedClock();
        var fake = new FakeLauncher();
        fake.Configure = v => v.Answer = FakeVmm.DefaultAnswer;
        await using var rig = await VmRig.FakeAsync(fake, clock, freeBytes: _ => 1L << 30);
        var key = VmRig.NewKey(MachineKind.Person);
        (await rig.RunAsync(key, "true").WaitAsync(Bound, Ct)).End.ShouldBe(RunEnd.Exited);
        rig.Backend.Backups.Start();

        var before = await rig.Runner.StatusAsync(Ct);
        before.Backups!.Night.ShouldBeNull();
        before.Backups.Hour.ShouldBe(3);

        await rig.Backend.Backups.RunNightAsync(new DateOnly(2026, 11, 28), Ct);
        var status = await rig.Runner.StatusAsync(Ct);

        status.Backups!.Night.ShouldBe(new DateOnly(2026, 11, 28));
        status.Backups.Skipped.ShouldBe(1);
        status.Warnings.ShouldContain("Workspace backups: last night (2026-11-28) 1 skipped for want of disk space.");
    }

    [Fact]
    public async Task No_finished_night_for_36_hours_is_a_warning()
    {
        var clock = new SteppedClock();
        await using var rig = await VmRig.FakeAsync(new FakeLauncher(), clock, freeBytes: _ => 100L << 30);
        rig.Backend.Backups.Start();
        var since = rig.Backend.Backups.WatchedSince;
        (await rig.Runner.StatusAsync(Ct)).Warnings.ShouldNotContain(w => w.StartsWith("Workspace backups: none", StringComparison.Ordinal));

        clock.Advance(TimeSpan.FromHours(37));

        (await rig.Runner.StatusAsync(Ct)).Warnings.ShouldContain($"Workspace backups: none has finished since {since.ToLocalTime():yyyy-MM-dd HH:mm}.");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}
