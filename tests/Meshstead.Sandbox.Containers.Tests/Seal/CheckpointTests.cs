// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// Checkpoints on real rootless Podman: a helper container snapshots the workspace volume into the workspace's own
/// checkpoint volume and restores it. The test looks at both volumes through an inspector of its own, a container
/// started by hand (root in the user namespace, with the read and search capabilities) that mounts the workspace
/// volume read-only and the checkpoint volume; the runner never sees it.
/// </summary>
[Collection("podman")]
public sealed class CheckpointTests(PodmanFixture podman) : IAsyncLifetime
{
    private readonly string _prefix = podman.NewPrefix();
    private readonly string _key = PodmanFixture.NewKey();
    private readonly string _x = NewId();
    private ContainerSandboxRunner _runner = null!;
    private string _inspector;

    public async ValueTask InitializeAsync() => _runner = await podman.StartRunnerAsync(_prefix);
    public async ValueTask DisposeAsync() => await podman.RemoveAllAsync(_prefix);

    private string CheckpointVolume => SandboxNames.CheckpointVolume(_prefix, _key);

    // ---- making one ------------------------------------------------------------------------------------------

    [Fact]
    public async Task the_first_change_of_a_turn_makes_a_checkpoint_and_later_ones_do_not()
    {
        (await Run("echo one > f")).ExitCode.ShouldBe(0);
        var first = await Run("echo two > f", _x);
        first.Checkpoint.ShouldBe(CheckpointState.Created);
        var second = await Run("echo three > f", _x);
        second.Checkpoint.ShouldBe(CheckpointState.Existing);
        (await Files()).ShouldBe([_x + ".tar.gz"]);

        // The file itself is what says so, not this process's memory of it: a new runner (a restarted service) finds it.
        var restarted = await podman.StartRunnerAsync(_prefix);
        (await Run(restarted, "echo four > f", _x)).Checkpoint.ShouldBe(CheckpointState.Existing);
        // Control: a new id in the same restarted service is made, not found.
        (await Run(restarted, "echo five > f", NewId())).Checkpoint.ShouldBe(CheckpointState.Created);
        (await Run("true")).Checkpoint.ShouldBe(CheckpointState.None);

        (await _runner.RestoreAsync(_key, _x, CancellationToken.None)).ShouldBeTrue();
        (await Run("cat f")).Stdout.ShouldBe("one\n");
    }

    [Fact]
    public async Task a_brand_new_workspace_first_seen_by_a_helper_stays_the_sandbox_users()
    {
        // A brand-new workspace: no container, no workspace volume, no checkpoint volume.
        (await VolumeExists(CheckpointVolume)).ShouldBeFalse();
        (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, _key))).ShouldBeFalse();

        var result = await Run("echo made > f; stat -c %u:%g /workspace", _x);
        result.Checkpoint.ShouldBe(CheckpointState.Created);
        result.ExitCode.ShouldBe(0, result.Stderr);
        // The helper reached the workspace volume first; it is still the sandbox user's.
        result.Stdout.ShouldBe("10001:10001\n");
        (await Files()).ShouldBe([_x + ".tar.gz"]);
        var labels = (await podman.Docker.Volumes.InspectAsync(CheckpointVolume)).Labels;
        labels[SealFlags.OwnerLabel].ShouldBe(_prefix);
        labels[SealFlags.WorkspaceLabel].ShouldBe(_key);
    }

    [Fact]
    public async Task a_checkpoint_volume_owned_by_namespace_root_is_still_written()
    {
        // No longer new: made by hand and mounted once by a 0:0 container, so the engine's first-mount chown is spent
        // and the volume is namespace root's, mode 0755. Only a helper that is that root, or may override, can write it.
        (await Run("echo a > f")).ExitCode.ShouldBe(0);
        await podman.Docker.Volumes.CreateAsync(new VolumesCreateParameters { Name = CheckpointVolume });
        (await Root("chmod 755 /checkpoints; stat -c '%u:%g %a' /checkpoints")).Stdout.ShouldBe("0:0 755\n");

        var result = await Run("echo b > f", _x);
        result.Checkpoint.ShouldBe(CheckpointState.Created);
        (await Files()).ShouldBe([_x + ".tar.gz"]);
    }

    [Fact]
    public async Task two_first_changes_at_once_make_one_checkpoint_before_either_runs()
    {
        (await Run("echo start > log.txt")).ExitCode.ShouldBe(0);
        var runs = await Task.WhenAll(Run("echo a >> log.txt", _x), Run("echo b >> log.txt", _x));
        foreach (var run in runs) run.ExitCode.ShouldBe(0, run.Stderr);
        runs.Select(r => r.Checkpoint).OrderBy(s => s).ShouldBe([CheckpointState.Created, CheckpointState.Existing]);
        (await Run("wc -l < log.txt")).Stdout.ShouldBe("3\n");   // control: both ran

        (await _runner.RestoreAsync(_key, _x, CancellationToken.None)).ShouldBeTrue();
        (await Run("cat log.txt")).Stdout.ShouldBe("start\n");
    }

    [Fact]
    public async Task a_first_change_is_not_held_for_minutes_by_another_turns_command()
    {
        using var stop = new CancellationTokenSource();
        var other = Run("sleep 3033", seconds: 300, ct: stop.Token);
        await WaitForAsync("^sleep 3033$");

        var clock = Stopwatch.StartNew();
        var result = await Run("touch ran", _x, seconds: 60);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30));
        // Control for the wait: it did wait for the other command, about the 15 s it is allowed.
        clock.Elapsed.ShouldBeGreaterThan(TimeSpan.FromSeconds(14));
        result.Checkpoint.ShouldBe(CheckpointState.CreatedWhileBusy);
        result.ExitCode.ShouldBe(0, result.Stderr);
        (await Run("test -e ran")).ExitCode.ShouldBe(0);
        (await Files()).ShouldBe([_x + ".tar.gz"]);

        stop.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => other);
    }

    [Fact]
    public async Task a_slow_checkpoint_does_not_push_the_call_past_its_timeout()
    {
        var slow = new SlowSnapshot();
        var runner = await podman.StartRunnerAsync(_prefix, slow);
        (await Run(runner, "true")).ExitCode.ShouldBe(0);

        slow.Delay = TimeSpan.FromSeconds(30);
        var clock = Stopwatch.StartNew();
        var result = await Run(runner, "touch ran", _x, seconds: 10);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15));
        result.Checkpoint.ShouldBe(CheckpointState.Failed);
        result.TimedOut.ShouldBeTrue();
        result.End.ShouldBe(RunEnd.NotStarted);
        await Task.Delay(TimeSpan.FromSeconds(2));
        (await Run(runner, "test -e ran")).ExitCode.ShouldBe(1, "a command was started after its budget ran out");

        // Control: the same call with a snapshot that is not held makes the checkpoint and runs.
        slow.Delay = TimeSpan.Zero;
        var control = await Run(runner, "touch ran", NewId(), seconds: 10);
        control.Checkpoint.ShouldBe(CheckpointState.Created);
        (await Run(runner, "test -e ran")).ExitCode.ShouldBe(0);
    }

    [Fact]
    public async Task a_failed_snapshot_still_runs_the_command_and_says_so()
    {
        // The checkpoint volume made by hand, 1 MiB, and filled: tar cannot write the snapshot.
        await podman.Docker.Volumes.CreateAsync(new VolumesCreateParameters
        {
            Name = CheckpointVolume,
            DriverOpts = new Dictionary<string, string> { ["type"] = "tmpfs", ["device"] = "tmpfs", ["o"] = "size=1m" },
        });
        (await Run("head -c 300000 /dev/urandom > noise")).ExitCode.ShouldBe(0);
        // A tmpfs volume lives while something mounts it: the inspector holds it from here on.
        (await Root("head -c 2M /dev/zero > /checkpoints/fill")).Exit.ShouldNotBe(0);

        var result = await Run("echo ran", _x);
        result.Checkpoint.ShouldBe(CheckpointState.Failed);
        result.ExitCode.ShouldBe(0, result.Stderr);
        result.Stdout.ShouldBe("ran\n");
        (await Files()).ShouldBe(["fill"], "the failed snapshot left its partial file");

        // Control: with room, the same id is made.
        (await Root("rm /checkpoints/fill")).Exit.ShouldBe(0);
        (await Run("echo ran", _x)).Checkpoint.ShouldBe(CheckpointState.Created);
        (await Files()).ShouldBe([_x + ".tar.gz"]);
    }

    // ---- what comes back ---------------------------------------------------------------------------------------

    [Fact]
    public async Task restore_brings_back_deleted_and_changed_files_and_removes_new_ones()
    {
        (await Run("""
            echo kept > kept.txt; echo old > changed.txt; mkdir -p empty deep/er; echo x > deep/er/f
            printf '#!/bin/sh\necho run\n' > tool.sh; chmod +x tool.sh; ln -s deep/er/f link; echo gone > deleted.txt
            """)).ExitCode.ShouldBe(0);
        var before = await Tree();
        before.ShouldContain("./tool.sh f 755 10001:10001");
        before.ShouldContain("./link l 777 10001:10001");
        before.ShouldContain("./empty d ");

        (await Run("""
            echo new > changed.txt; rm -r deleted.txt empty deep; chmod -x tool.sh; rm link; echo fresh > new.txt; mkdir newdir
            """, _x)).Checkpoint.ShouldBe(CheckpointState.Created);
        // Control: the changes are there.
        (await Tree()).ShouldNotBe(before);

        (await _runner.RestoreAsync(_key, _x, CancellationToken.None)).ShouldBeTrue();
        (await Tree()).ShouldBe(before);
        (await Run("./tool.sh; readlink link; cat changed.txt")).Stdout.ShouldBe("run\ndeep/er/f\nold\n");
    }

    [Fact]
    public async Task a_workspace_made_unreadable_is_still_checkpointed_and_restored()
    {
        const string lockUp = "echo secret > f; mkdir d; echo inner > d/inner; chmod 000 d/inner; chmod 500 d; chmod 000 f";
        const string wipe = "chmod -R u+rwx /workspace; rm -rf /workspace/* /workspace/.[!.]*; ls -A | wc -l";
        (await Run(lockUp)).ExitCode.ShouldBe(0);
        var locked = await Tree();
        locked.ShouldContain("./f f 0 10001:10001");
        locked.ShouldContain("./d d 500 10001:10001");
        locked.ShouldContain("./d/inner f 0 10001:10001");

        var wiped = await Run(wipe, _x);
        wiped.Checkpoint.ShouldBe(CheckpointState.Created);
        wiped.Stdout.ShouldBe("0\n");   // control: it is all gone
        (await _runner.RestoreAsync(_key, _x, CancellationToken.None)).ShouldBeTrue();
        (await Tree()).ShouldBe(locked);

        // The modes change after the checkpoint: the restore's own "before undo" snapshot must read them.
        var other = PodmanFixture.NewKey();
        var y = NewId();
        (await RunIn(other, "echo plain > p")).ExitCode.ShouldBe(0);
        var lockedAfter = await RunIn(other, lockUp, y);
        lockedAfter.Checkpoint.ShouldBe(CheckpointState.Created);
        lockedAfter.ExitCode.ShouldBe(0);
        (await _runner.RestoreAsync(other, y, CancellationToken.None)).ShouldBeTrue();
        (await RunIn(other, "ls -A; cat p")).Stdout.ShouldBe("p\nplain\n");
        // And that snapshot holds the locked state: redoing brings it back.
        (await _runner.RestoreAsync(other, CheckpointId.BeforeUndoOf(y), CancellationToken.None)).ShouldBeTrue();
        (await RunIn(other, "stat -c '%n %a' f d d/inner")).Stdout.ShouldBe("f 0\nd 500\nd/inner 0\n");
    }

    [Fact]
    public async Task a_workspace_with_its_own_git_repository_comes_back_whole()
    {
        (await Run("git init -q repo && cd repo && echo one > a && git add a && git -c user.name=t -c user.email=t@t commit -qm first && git log --oneline | wc -l"))
            .Stdout.ShouldBe("1\n");
        var broken = await Run("rm -rf repo/.git; cd repo && git log", _x);
        broken.Checkpoint.ShouldBe(CheckpointState.Created);
        broken.ExitCode.ShouldNotBe(0);   // control: the repository is gone

        (await _runner.RestoreAsync(_key, _x, CancellationToken.None)).ShouldBeTrue();
        var log = await Run("cd repo && git log --format=%s && git status --porcelain");
        log.ExitCode.ShouldBe(0, log.Stderr);
        log.Stdout.ShouldBe("first\n");
    }

    [Fact]
    public async Task a_command_cannot_delete_its_own_undo()
    {
        (await Run("echo precious > p; mkdir d; echo q > d/q; echo h > .hidden")).ExitCode.ShouldBe(0);
        var before = await Tree();
        var wiped = await Run("rm -rf / 2>/dev/null; rm -rf /workspace/* /workspace/.[!.]*; ls -A /workspace | wc -l; test -e /checkpoints", _x);
        wiped.Checkpoint.ShouldBe(CheckpointState.Created);
        wiped.Stdout.ShouldBe("0\n");   // control: the command did delete everything it could see
        wiped.ExitCode.ShouldBe(1);

        (await Files()).ShouldBe([_x + ".tar.gz"]);
        (await _runner.RestoreAsync(_key, _x, CancellationToken.None)).ShouldBeTrue();
        (await Tree()).ShouldBe(before);
    }

    [Fact]
    public async Task an_undo_can_be_redone_and_undone_again()
    {
        var undoX = CheckpointId.BeforeUndoOf(_x);
        (await Run("echo a > f")).ExitCode.ShouldBe(0);
        (await Run("echo b > f", _x)).Checkpoint.ShouldBe(CheckpointState.Created);

        (await _runner.RestoreAsync(_key, _x, CancellationToken.None)).ShouldBeTrue();
        (await Run("cat f")).Stdout.ShouldBe("a\n");
        (await _runner.RestoreAsync(_key, undoX, CancellationToken.None)).ShouldBeTrue();
        (await Run("cat f")).Stdout.ShouldBe("b\n");
        // Restoring an undo point writes no undo of the undo, and a redo's copy is dropped once it has been used: it must
        // never be found by a later undo of the same checkpoint, which keeps a copy that is already there.
        (await Files()).ShouldBe([_x + ".tar.gz"]);

        (await _runner.RestoreAsync(_key, _x, CancellationToken.None)).ShouldBeTrue();
        (await Run("cat f")).Stdout.ShouldBe("a\n");
        (await _runner.RestoreAsync(_key, undoX, CancellationToken.None)).ShouldBeTrue();
        (await Run("cat f")).Stdout.ShouldBe("b\n");
    }

    // ---- what a restore does to what is running, and to a caller that gives up ---------------------------------

    [Fact]
    public async Task a_restore_stops_what_is_running_and_does_not_wait_for_it()
    {
        (await Run("echo a > f", _x)).Checkpoint.ShouldBe(CheckpointState.Created);
        (await Run("nohup sleep 3032 >/dev/null 2>&1 &")).ExitCode.ShouldBe(0);
        var running = Run("sleep 3031", seconds: 300);
        await WaitForAsync("^sleep 3031$");
        // Control: both are running before the restore.
        (await Run("pgrep -f '^sleep 3031$' >/dev/null && pgrep -f '^sleep 3032$' >/dev/null")).ExitCode.ShouldBe(0);

        var clock = Stopwatch.StartNew();
        (await _runner.RestoreAsync(_key, _x, CancellationToken.None)).ShouldBeTrue();
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15));
        var ended = await running.WaitAsync(TimeSpan.FromSeconds(15));
        ended.ExitCode.ShouldNotBe(0);
        (await Run("pgrep -f '^sleep 303[12]$'")).ExitCode.ShouldBe(1);
    }

    [Fact]
    public async Task an_abandoned_restore_before_it_starts_changes_nothing()
    {
        (await Run("echo a > f")).ExitCode.ShouldBe(0);
        (await Run("echo b > f", _x)).Checkpoint.ShouldBe(CheckpointState.Created);
        var container = (await ContainersOf(_key)).ShouldHaveSingleItem().ID;
        var checkpoints = await Root("ls -l --time-style=full-iso /checkpoints");

        using var gaveUp = new CancellationTokenSource();
        gaveUp.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => _runner.RestoreAsync(_key, _x, gaveUp.Token));

        (await Run("cat f")).Stdout.ShouldBe("b\n");
        (await Root("ls -l --time-style=full-iso /checkpoints")).ShouldBe(checkpoints);
        (await Files()).ShouldBe([_x + ".tar.gz"]);
        (await ContainersOf(_key)).ShouldHaveSingleItem().ID.ShouldBe(container);
        // Control: the same restore, not abandoned, does change them.
        (await _runner.RestoreAsync(_key, _x, CancellationToken.None)).ShouldBeTrue();
        (await Run("cat f")).Stdout.ShouldBe("a\n");
    }

    [Fact]
    public async Task a_restore_abandoned_after_it_started_still_finishes()
    {
        using var gaveUp = new CancellationTokenSource();
        var undoX = CheckpointId.BeforeUndoOf(_x);
        var undoSeen = false;
        var abandon = new AbandonBeforeRestore(async () =>
        {
            undoSeen = (await Files()).Contains(undoX + ".tar.gz");
            gaveUp.Cancel();
            await Task.Delay(TimeSpan.FromMilliseconds(500));
        });
        var runner = await podman.StartRunnerAsync(_prefix, abandon);
        (await Run(runner, "for i in $(seq 200); do echo old > f$i; done")).ExitCode.ShouldBe(0);
        var before = await Tree();
        (await Run(runner, "rm f*; for i in $(seq 300); do echo new > g$i; done", _x)).Checkpoint.ShouldBe(CheckpointState.Created);

        abandon.Armed = true;
        try
        {
            await runner.RestoreAsync(_key, _x, gaveUp.Token);
        }
        catch (OperationCanceledException)
        {
            // The caller is gone; what it would have been told does not matter, the files do.
        }
        undoSeen.ShouldBeTrue("the token was cancelled before the before-undo snapshot existed");
        gaveUp.IsCancellationRequested.ShouldBeTrue();   // control: it was cancelled mid-restore
        (await Tree()).ShouldBe(before);
    }

    [Fact]
    public async Task a_restore_whose_before_undo_snapshot_fails_changes_nothing()
    {
        // A 1 MiB checkpoint volume: room for the checkpoint, then filled, so the "before undo" copy cannot be written.
        await podman.Docker.Volumes.CreateAsync(new VolumesCreateParameters
        {
            Name = CheckpointVolume,
            DriverOpts = new Dictionary<string, string> { ["type"] = "tmpfs", ["device"] = "tmpfs", ["o"] = "size=1m" },
        });
        (await Run("echo a > f")).ExitCode.ShouldBe(0);
        // A tmpfs volume lives while something mounts it: the inspector holds it for the whole test.
        (await Root("true")).Exit.ShouldBe(0);
        (await Run("echo b > f; head -c 300000 /dev/urandom > noise", _x)).Checkpoint.ShouldBe(CheckpointState.Created);
        var before = await Tree();
        (await Root("head -c 2M /dev/zero > /checkpoints/fill")).Exit.ShouldNotBe(0);

        var ex = await Should.ThrowAsync<CheckpointFailedException>(() => _runner.RestoreAsync(_key, _x, CancellationToken.None));
        ex.Message.ShouldBe(Checkpoints.NothingRestored);
        (await Tree()).ShouldBe(before);
        (await Files()).ShouldBe([_x + ".tar.gz", "fill"]);

        // Control: with room for it, the same restore goes through.
        (await Root("rm /checkpoints/fill")).Exit.ShouldBe(0);
        (await _runner.RestoreAsync(_key, _x, CancellationToken.None)).ShouldBeTrue();
        (await Run("cat f; ls")).Stdout.ShouldBe("a\nf\n");
    }

    [Fact]
    public async Task a_snapshot_cut_off_mid_tar_leaves_no_partial_file()
    {
        // A 20 GiB sparse file: no disk, but tar (without --sparse) reads every zero of it, so it is still writing when
        // the snapshot's share of a 4 s budget runs out, on any machine.
        (await Run("truncate -s 20G big")).ExitCode.ShouldBe(0);
        (await Root("true")).Exit.ShouldBe(0);

        var clock = Stopwatch.StartNew();
        var run = Run("touch ran", _x, seconds: 4);
        var partialSeen = false;
        while (!run.IsCompleted)
        {
            if ((await Files()).Any(f => f.EndsWith(".partial", StringComparison.Ordinal))) partialSeen = true;
            await Task.Delay(100);
        }
        var result = await run;
        result.Checkpoint.ShouldBe(CheckpointState.Failed);
        // Removing the cut-off helper does not wait out a stop timeout: the budget, then the clearing helper.
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(4 + 6));
        partialSeen.ShouldBeTrue("control: the snapshot was cut off with its partial file written");
        (await Files()).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_restore_that_changed_nothing_says_so_through_the_api()
    {
        await podman.Docker.Volumes.CreateAsync(new VolumesCreateParameters
        {
            Name = CheckpointVolume,
            DriverOpts = new Dictionary<string, string> { ["type"] = "tmpfs", ["device"] = "tmpfs", ["o"] = "size=1m" },
        });
        (await Run("echo a > f")).ExitCode.ShouldBe(0);
        (await Root("true")).Exit.ShouldBe(0);   // the inspector holds the tmpfs volume for the whole test
        (await Run("echo b > f; head -c 300000 /dev/urandom > noise", _x)).Checkpoint.ShouldBe(CheckpointState.Created);
        (await Root("head -c 2M /dev/zero > /checkpoints/fill")).Exit.ShouldNotBe(0);
        var before = await Tree();

        await using var host = await podman.StartHostAsync(_prefix);
        var response = await PodmanFixture.Client(host).PostAsync($"/v1/workspaces/{_key}/checkpoints/{_x}/restore", null);
        response.StatusCode.ShouldBe(System.Net.HttpStatusCode.InternalServerError);
        var problem = await response.Content.ReadFromJsonAsync<Problem>();
        problem.Detail.ShouldBe("The checkpoint could not be restored; the workspace's files were not changed.");
        problem.HalfRestored.ShouldBe(false);
        (await Tree()).ShouldBe(before);
    }

    [Fact]
    public async Task a_restore_left_half_done_says_so_and_names_its_undo_point_through_the_api()
    {
        (await Run("for i in $(seq 300); do head -c 2000 /dev/urandom > old$i; done")).ExitCode.ShouldBe(0);
        (await Run("rm old*; echo now > now", _x)).Checkpoint.ShouldBe(CheckpointState.Created);
        var now = await Tree();
        // The archive cut in half: unpacking starts, then fails.
        (await Root($"f=/checkpoints/{_x}.tar.gz; truncate -s $(( $(stat -c %s $f) / 2 )) $f")).Exit.ShouldBe(0);

        await using var host = await podman.StartHostAsync(_prefix);
        var client = PodmanFixture.Client(host);
        var response = await client.PostAsync($"/v1/workspaces/{_key}/checkpoints/{_x}/restore", null);
        response.StatusCode.ShouldBe(System.Net.HttpStatusCode.InternalServerError);
        var problem = await response.Content.ReadFromJsonAsync<Problem>();
        problem.Detail.ShouldBe(
            $"The checkpoint was only partly put back: the workspace is half restored. Its state from before this restore is kept as checkpoint undo-{_x}; restore that to go back.");
        // Marked so a caller can tell without reading the words.
        problem.HalfRestored.ShouldBe(true);
        (await Tree()).ShouldNotBe(now);   // control: it is half restored

        // What the message says works: the undo point puts the workspace back as it was, and is then dropped.
        (await client.PostAsync($"/v1/workspaces/{_key}/checkpoints/undo-{_x}/restore", null)).StatusCode.ShouldBe(System.Net.HttpStatusCode.NoContent);
        (await Tree()).ShouldBe(now);
        (await Files()).ShouldBe([_x + ".tar.gz"]);
    }

    [Fact]
    public async Task an_undo_tried_again_after_a_half_done_one_keeps_the_first_copy()
    {
        (await Run("for i in $(seq 300); do head -c 2000 /dev/urandom > old$i; done")).ExitCode.ShouldBe(0);
        (await Run("rm old*; echo now > now", _x)).Checkpoint.ShouldBe(CheckpointState.Created);
        var now = await Tree();
        (await Root($"f=/checkpoints/{_x}.tar.gz; truncate -s $(( $(stat -c %s $f) / 2 )) $f")).Exit.ShouldBe(0);

        (await Should.ThrowAsync<CheckpointFailedException>(() => _runner.RestoreAsync(_key, _x, CancellationToken.None))).HalfRestored.ShouldBeTrue();
        var half = await Tree();
        half.ShouldNotBe(now);   // control: the first try left it half restored
        // Tried again: half restored again. Its "before undo" copy must still be the state from before the first try, not
        // the half-restored one, or the way back is lost.
        (await Should.ThrowAsync<CheckpointFailedException>(() => _runner.RestoreAsync(_key, _x, CancellationToken.None))).HalfRestored.ShouldBeTrue();

        (await _runner.RestoreAsync(_key, CheckpointId.BeforeUndoOf(_x), CancellationToken.None)).ShouldBeTrue();
        (await Tree()).ShouldBe(now);
    }

    [Fact]
    public async Task an_undo_asked_to_replace_the_copy_saves_the_files_as_they_are_now()
    {
        var undoX = CheckpointId.BeforeUndoOf(_x);
        (await Run("echo a > f")).ExitCode.ShouldBe(0);
        (await Run("echo b > f", _x)).Checkpoint.ShouldBe(CheckpointState.Created);
        // A copy left over (a redo whose clearing-up failed): it holds "b".
        (await _runner.RestoreAsync(_key, _x, CancellationToken.None)).ShouldBeTrue();
        (await Files()).ShouldContain(undoX + ".tar.gz");
        (await Run("echo c > f")).ExitCode.ShouldBe(0);

        // The core knows of no undo left half done here, so it asks for the copy to be made afresh.
        (await _runner.RestoreAsync(_key, _x, replaceCopy: true, CancellationToken.None)).ShouldBeTrue();
        (await Run("cat f")).Stdout.ShouldBe("a\n");

        (await _runner.RestoreAsync(_key, undoX, CancellationToken.None)).ShouldBeTrue();
        (await Run("cat f")).Stdout.ShouldBe("c\n");
    }

    [Fact]
    public async Task a_restore_that_fails_after_its_copy_drops_the_copy()
    {
        var abandon = new AbandonBeforeRestore(() => throw new InvalidOperationException("the engine went away"));
        var runner = await podman.StartRunnerAsync(_prefix, abandon);
        (await Run(runner, "echo a > f")).ExitCode.ShouldBe(0);
        (await Run(runner, "echo b > f", _x)).Checkpoint.ShouldBe(CheckpointState.Created);
        var b = await Tree();

        abandon.Armed = true;
        var ex = await Should.ThrowAsync<CheckpointFailedException>(() => runner.RestoreAsync(_key, _x, CancellationToken.None));
        ex.Message.ShouldBe(Checkpoints.NothingRestored);
        ex.HalfRestored.ShouldBeFalse();
        (await Tree()).ShouldBe(b);
        // Nothing was restored, so there is nothing to go back to: a copy left here would be kept by the next undo of this
        // checkpoint in place of the state it should save.
        (await Files()).ShouldBe([_x + ".tar.gz"]);

        // Control: the next undo saves the state as it is then, and its redo brings that back.
        abandon.Armed = false;
        (await Run(runner, "echo c > f")).ExitCode.ShouldBe(0);
        (await runner.RestoreAsync(_key, _x, CancellationToken.None)).ShouldBeTrue();
        (await Run(runner, "cat f")).Stdout.ShouldBe("a\n");
        (await runner.RestoreAsync(_key, CheckpointId.BeforeUndoOf(_x), CancellationToken.None)).ShouldBeTrue();
        (await Run(runner, "cat f")).Stdout.ShouldBe("c\n");
    }

    // ---- what does not get restored ----------------------------------------------------------------------------

    [Fact]
    public async Task a_restore_of_an_unknown_checkpoint_changes_nothing()
    {
        (await Run("echo a > f; nohup sleep 3034 >/dev/null 2>&1 &")).ExitCode.ShouldBe(0);
        var container = (await ContainersOf(_key)).ShouldHaveSingleItem().ID;

        // No checkpoint volume at all: none is made.
        (await _runner.RestoreAsync(_key, _x, CancellationToken.None)).ShouldBeFalse();
        (await VolumeExists(CheckpointVolume)).ShouldBeFalse();

        // A checkpoint volume holding another id.
        var other = NewId();
        (await Run("echo b > f", other)).Checkpoint.ShouldBe(CheckpointState.Created);
        (await _runner.RestoreAsync(_key, _x, CancellationToken.None)).ShouldBeFalse();
        (await Files()).ShouldBe([other + ".tar.gz"]);
        (await Run("cat f; pgrep -f '^sleep 3034$' >/dev/null && echo alive")).Stdout.ShouldBe("b\nalive\n");
        (await ContainersOf(_key)).ShouldHaveSingleItem().ID.ShouldBe(container);
        // Control: the id it holds is restored, and that does end what ran.
        (await _runner.RestoreAsync(_key, other, CancellationToken.None)).ShouldBeTrue();
        (await Run("cat f; pgrep -f '^sleep 3034$' >/dev/null && echo alive")).Stdout.ShouldBe("a\n");
    }

    // ---- limits --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task only_ten_checkpoints_are_kept()
    {
        var keep = podman.Settings(_prefix).KeepCheckpoints;
        keep.ShouldBe(10);
        var ids = Enumerable.Range(0, keep).Select(_ => NewId()).ToArray();
        (await Run("echo a > f", ids[0])).Checkpoint.ShouldBe(CheckpointState.Created);
        // Nine more by hand, each a minute newer than the one before; ids[0] the oldest.
        var script = string.Join("; ", ids.Select((id, i) =>
            (i == 0 ? "" : $"cp -p /checkpoints/{ids[0]}.tar.gz /checkpoints/{id}.tar.gz; ")
            + $"touch -d '{keep - i} minutes ago' /checkpoints/{id}.tar.gz"));
        (await Root(script)).Exit.ShouldBe(0);
        (await Files()).Count.ShouldBe(keep);   // control: ten is not over the limit

        var newest = NewId();
        (await Run("echo b > f", newest)).Checkpoint.ShouldBe(CheckpointState.Created);
        var left = await Files();
        left.Count.ShouldBe(keep);
        left.ShouldNotContain(ids[0] + ".tar.gz");
        left.ShouldContain(ids[1] + ".tar.gz");
        left.ShouldContain(newest + ".tar.gz");

        // This runner made ids[0] itself; once it is pruned, it is not reported as still there.
        (await Run("echo c > f", ids[0])).Checkpoint.ShouldBe(CheckpointState.Created);
        (await Files()).ShouldContain(ids[0] + ".tar.gz");
    }

    [Fact]
    public async Task a_checkpoint_older_than_seven_days_is_dropped()
    {
        podman.Settings(_prefix).CheckpointDays.ShouldBe(7);
        var (old, young) = (NewId(), NewId());
        (await Run("echo a > f", old)).Checkpoint.ShouldBe(CheckpointState.Created);
        (await Run("echo b > f", young)).Checkpoint.ShouldBe(CheckpointState.Created);
        (await Root($"touch -d '7 days ago 5 minutes ago' /checkpoints/{old}.tar.gz; touch -d '6 days ago 23 hours ago' /checkpoints/{young}.tar.gz"))
            .Exit.ShouldBe(0);

        var newest = NewId();
        (await Run("echo c > f", newest)).Checkpoint.ShouldBe(CheckpointState.Created);
        // Control: the one just under seven days stays.
        (await Files()).ShouldBe(new[] { young + ".tar.gz", newest + ".tar.gz" }.Order(StringComparer.Ordinal).ToList());
    }

    // ---- the seal --------------------------------------------------------------------------------------------

    [Fact]
    public async Task the_helper_has_exactly_its_own_flags()
    {
        (await Run("head -c 100M /dev/urandom > big")).ExitCode.ShouldBe(0);
        var settings = podman.Settings(_prefix);
        var helper = await CatchHelperAsync(_runner.Checkpoints.EnsureAsync(_key, _x, TimeSpan.FromSeconds(60), CancellationToken.None));
        var inspect = helper.Inspect;
        var host = inspect.HostConfig;
        var workspaceVolume = SandboxNames.WorkspaceVolume(_prefix, _key);

        host.NetworkMode.ShouldBe("none");
        host.Privileged.ShouldBeFalse();
        host.ReadonlyRootfs.ShouldBeTrue();
        // Exactly no-new-privileges and the profile, and its own limits (today's 1 GB and 256), not a workspace's.
        host.SecurityOpt.ShouldBe(["no-new-privileges", _runner.Seal.Profile.SecurityOption]);
        host.Memory.ShouldBe(1024L * 1024 * 1024);
        host.MemorySwap.ShouldBe(1024L * 1024 * 1024);
        host.PidsLimit.ShouldBe(256);
        settings.MemoryMb.ShouldBeGreaterThan(1024, "control: a workspace's limit is not the helper's");
        host.NanoCPUs.ShouldBe(_runner.Seal.CpuLimit ? (long)(settings.Cpus * 1_000_000_000) : 0);
        inspect.Config.User.ShouldBe("0:0");
        inspect.Config.StopSignal.ShouldBeOneOf("SIGKILL", "KILL", "9");
        inspect.Config.Image.ShouldBe(settings.Image);
        inspect.Config.Labels[SealFlags.OwnerLabel].ShouldBe(_prefix);
        inspect.Config.Labels[SealFlags.RoleLabel].ShouldBe("helper");
        // Podman reports as added only what is not in its default set; what the process holds is checked inside, below.
        (host.CapAdd ?? []).Select(c => c.Replace("CAP_", "")).ShouldAllBe(c => HelperFlags.Capabilities.Contains(c));
        // Podman reports some or all of the mounts as binds too (4.9 both, 5.7 one), with options that vary; nothing else
        // may be bound. Read-only or not is taken from the mounts, and from inside, below.
        (host.Binds ?? []).ShouldAllBe(b => b.StartsWith(workspaceVolume + ":/workspace:") || b.StartsWith(CheckpointVolume + ":/checkpoints:"));
        (host.Devices ?? []).ShouldBeEmpty();
        (host.Tmpfs ?? new Dictionary<string, string>()).ShouldBeEmpty();

        // Two mounts and no third: the workspace read-only, the checkpoints writable.
        inspect.Mounts.Count.ShouldBe(2);
        var workspace = inspect.Mounts.Single(m => m.Destination == "/workspace");
        workspace.Name.ShouldBe(workspaceVolume);
        workspace.RW.ShouldBeFalse();
        var checkpoints = inspect.Mounts.Single(m => m.Destination == "/checkpoints");
        checkpoints.Name.ShouldBe(CheckpointVolume);
        checkpoints.RW.ShouldBeTrue();

        // Inside it: exactly the four capabilities, and the root it runs as is not the host's.
        helper.Id.ShouldBe("0\n");   // control: it is uid 0 in its own namespace
        helper.CapEff.ShouldBe(0b1111UL, "CHOWN, DAC_OVERRIDE, DAC_READ_SEARCH and FOWNER are bits 0 to 3, and nothing else");
        helper.CapBnd.ShouldBe(0b1111UL, "nothing else can be gained either");
        var rootMap = helper.UidMap.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Single(f => f[0] == "0");
        rootMap[1].ShouldNotBe("0", "uid 0 in the helper is uid 0 on the host");
        helper.WritesWorkspace.ShouldBeFalse("a snapshot's helper could write the workspace");

        (await helper.Done).ShouldBe(CheckpointState.Created);

        // A restore's helper: the same flags, both mounts writable.
        var restoring = await CatchHelperAsync(_runner.RestoreAsync(_key, _x, CancellationToken.None),
            i => i.Mounts.Count == 2 && i.Mounts.Any(m => m.Destination == "/workspace" && m.RW));
        restoring.Inspect.Config.User.ShouldBe("0:0");
        restoring.CapEff.ShouldBe(0b1111UL);
        restoring.CapBnd.ShouldBe(0b1111UL);
        restoring.WritesWorkspace.ShouldBeTrue();   // control for the probe: a restore's helper can
        // It only reads the archives (the "before undo" copy is a snapshot helper of its own): the checkpoints are read-only.
        restoring.Inspect.Mounts.Single(m => m.Destination == "/checkpoints").RW.ShouldBeFalse();
        restoring.WritesCheckpoints.ShouldBeFalse("a restore's helper could write the checkpoints");
        helper.WritesCheckpoints.ShouldBeTrue();   // control for that probe: a snapshot's helper can
        restoring.Inspect.HostConfig.ReadonlyRootfs.ShouldBeTrue();
        restoring.Inspect.HostConfig.NetworkMode.ShouldBe("none");
        restoring.Inspect.Mounts.Select(m => m.Name).Order().ShouldBe(new[] { workspaceVolume, CheckpointVolume }.Order());
        (await restoring.Done).ShouldBeTrue();
    }

    [Fact]
    public async Task the_workspace_container_cannot_see_checkpoints()
    {
        (await Run("head -c 100M /dev/urandom > big")).ExitCode.ShouldBe(0);
        var helper = await CatchHelperAsync(_runner.Checkpoints.EnsureAsync(_key, _x, TimeSpan.FromSeconds(60), CancellationToken.None));
        (await helper.Done).ShouldBe(CheckpointState.Created);

        var look = await Run("test -e /checkpoints; echo $?; grep -c ckpt /proc/self/mountinfo");
        look.Stdout.ShouldBe("1\n0\n");
        // Its volume and its network socket's folder, and no checkpoint volume.
        var mounts = (await podman.Docker.Containers.InspectContainerAsync((await ContainersOf(_key)).Single().ID)).Mounts;
        mounts.Select(m => m.Destination).Order(StringComparer.Ordinal).ShouldBe(["/run/meshstead", "/workspace"]);
        mounts.Single(m => m.Destination == "/workspace").Name.ShouldBe(SandboxNames.WorkspaceVolume(_prefix, _key));
        // Control: the helper that made it had the checkpoint volume as its second mount.
        helper.Inspect.Mounts.Count.ShouldBe(2);
        helper.Inspect.Mounts.ShouldContain(m => m.Name == CheckpointVolume);
    }

    // ---- helpers --------------------------------------------------------------------------------------------

    private static string NewId() => CheckpointId.ForTurn(Guid.NewGuid());

    private Task<RunResult> Run(string command, string checkpoint = null, int seconds = 30, CancellationToken ct = default) =>
        Run(_runner, _key, command, checkpoint, seconds, ct);

    private Task<RunResult> RunIn(string key, string command, string checkpoint = null) => Run(_runner, key, command, checkpoint);

    private Task<RunResult> Run(ContainerSandboxRunner runner, string command, string checkpoint = null, int seconds = 30) =>
        Run(runner, _key, command, checkpoint, seconds);

    private static Task<RunResult> Run(ContainerSandboxRunner runner, string key, string command, string checkpoint, int seconds = 30, CancellationToken ct = default) =>
        runner.RunAsync(new RunSpec(key, ["bash", "-lc", command], null, TimeSpan.FromSeconds(seconds), SandboxLimits.MaxOutputBytes, checkpoint), ct);

    /// <summary>The checkpoint volume's files, by name.</summary>
    private async Task<List<string>> Files()
    {
        var (exit, stdout) = await Root("ls -A /checkpoints");
        exit.ShouldBe(0);
        return stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>Every entry of the workspace (path, type, mode, owner, size, link target) and every file's checksum, seen as root.</summary>
    private async Task<string> Tree()
    {
        var (exit, stdout) = await Root(
            "cd /workspace && find . -printf '%p %y %m %U:%G %s %l\\n' | LC_ALL=C sort && find . -type f -exec md5sum {} + | LC_ALL=C sort");
        exit.ShouldBe(0);
        return stdout;
    }

    /// <summary>
    /// Runs a shell command in the test's own inspector (made on first use, once the workspace's volume exists): root in
    /// the user namespace with the capabilities to read anything, the workspace volume read-only, the checkpoint volume.
    /// </summary>
    private async Task<(long Exit, string Stdout)> Root(string command)
    {
        _inspector ??= await StartInspectorAsync();
        return await ExecByHand(_inspector, command, "0:0");
    }

    private async Task<string> StartInspectorAsync()
    {
        var created = await podman.Docker.Containers.CreateContainerAsync(new CreateContainerParameters
        {
            Name = $"{_prefix}-inspector-{Guid.NewGuid():N}",
            Image = PodmanFixture.Image,
            User = "0:0",
            Cmd = ["tail", "-f", "/dev/null"],
            HostConfig = new HostConfig
            {
                NetworkMode = "none",
                Init = true,
                CapDrop = ["ALL"],
                CapAdd = ["DAC_OVERRIDE", "DAC_READ_SEARCH", "FOWNER"],
                Mounts =
                [
                    new Mount { Type = "volume", Source = SandboxNames.WorkspaceVolume(_prefix, _key), Target = "/workspace", ReadOnly = true },
                    new Mount { Type = "volume", Source = CheckpointVolume, Target = "/checkpoints" },
                ],
            },
        });
        await podman.Docker.Containers.StartContainerAsync(created.ID, new ContainerStartParameters());
        return created.ID;
    }

    private async Task<(long Exit, string Stdout)> ExecByHand(string id, string command, string user)
    {
        var exec = await podman.Docker.Exec.CreateContainerExecAsync(id, new ContainerExecCreateParameters
        {
            AttachStdout = true,
            AttachStderr = true,
            User = user,
            Cmd = ["sh", "-c", command],
        });
        string stdout;
        using (var stream = await podman.Docker.Exec.StartContainerExecAsync(exec.ID, new ContainerExecStartParameters()))
            (stdout, _) = await stream.ReadOutputToEndAsync(CancellationToken.None);
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var inspect = await podman.Docker.Exec.InspectContainerExecAsync(exec.ID);
            if (!inspect.Running) return (inspect.ExitCode ?? -1, stdout);
            await Task.Delay(50);
        }
        throw new TimeoutException("The exec did not end.");
    }

    private async Task<bool> VolumeExists(string name)
    {
        try
        {
            await podman.Docker.Volumes.InspectAsync(name);
            return true;
        }
        catch (DockerApiException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    private async Task<IList<ContainerListResponse>> ContainersOf(string key)
    {
        var name = SandboxNames.Container(_prefix, key);
        var all = await podman.Docker.Containers.ListContainersAsync(new ContainersListParameters { All = true });
        return all.Where(c => c.Names.Any(n => n.TrimStart('/') == name)).ToList();
    }

    private async Task WaitForAsync(string pattern)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if ((await ContainersOf(_key)).SingleOrDefault() is { State: "running" } container
                && (await ExecByHand(container.ID, $"pgrep -f '{pattern}'", SealFlags.User)).Exit == 0)
                return;
            await Task.Delay(100);
        }
        throw new TimeoutException($"No process matching {pattern} started.");
    }

    private sealed record Caught<T>(ContainerInspectResponse Inspect, string Id, ulong CapEff, ulong CapBnd, string UidMap, bool WritesWorkspace, bool WritesCheckpoints, Task<T> Done);

    /// <summary>
    /// Watches the engine for this prefix's helper while <paramref name="work"/> runs, and looks at it from outside
    /// (inspect) and inside (an exec as its own user) while it is running.
    /// </summary>
    private async Task<Caught<T>> CatchHelperAsync<T>(Task<T> work, Func<ContainerInspectResponse, bool> wanted = null)
    {
        while (!work.IsCompleted)
        {
            var helpers = await podman.Docker.Containers.ListContainersAsync(new ContainersListParameters
            {
                Filters = new Dictionary<string, IDictionary<string, bool>>
                {
                    ["label"] = new Dictionary<string, bool> { [$"{SealFlags.RoleLabel}=helper"] = true, [$"{SealFlags.OwnerLabel}={_prefix}"] = true },
                },
            });
            foreach (var found in helpers.Where(h => h.State == "running"))
            {
                try
                {
                    var inspect = await podman.Docker.Containers.InspectContainerAsync(found.ID);
                    if (wanted is not null && !wanted(inspect)) continue;
                    var (_, inside) = await ExecByHand(found.ID, "id -u; grep CapEff /proc/self/status; grep CapBnd /proc/self/status; touch /workspace/.probe 2>/dev/null && rm /workspace/.probe; echo $?; touch /checkpoints/.probe 2>/dev/null && rm /checkpoints/.probe; echo $?; echo ---; cat /proc/self/uid_map", "");
                    var parts = inside.Split("---\n");
                    var lines = parts[0].Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    var capEff = ulong.Parse(lines[1].Split(':')[1].Trim(), NumberStyles.HexNumber);
                    var capBnd = ulong.Parse(lines[2].Split(':')[1].Trim(), NumberStyles.HexNumber);
                    return new Caught<T>(inspect, lines[0] + "\n", capEff, capBnd, parts[1], lines[3] == "0", lines[4] == "0", work);
                }
                catch (DockerApiException)
                {
                    // It ended between the listing and the look; the next one is caught.
                }
            }
            await Task.Delay(20);
        }
        throw new InvalidOperationException("The work ended before its helper was caught running.");
    }

    private sealed record Problem(string Title, int? Status, string Detail, bool? HalfRestored);

    /// <summary>Holds each snapshot for <see cref="Delay"/>.</summary>
    private sealed class SlowSnapshot : IRunnerDelays
    {
        public TimeSpan Delay { get; set; }
        public Task BeforeContainerReadyAsync() => Task.CompletedTask;
        public Task BeforeSnapshotAsync() => Delay > TimeSpan.Zero ? Task.Delay(Delay) : Task.CompletedTask;
    }

    /// <summary>Once armed, runs its action when a restore is about to empty the workspace.</summary>
    private sealed class AbandonBeforeRestore(Func<Task> action) : IRunnerDelays
    {
        public bool Armed { get; set; }
        public Task BeforeContainerReadyAsync() => Task.CompletedTask;
        public Task BeforeSnapshotAsync() => Task.CompletedTask;
        public Task BeforeRestoreAsync() => Armed ? action() : Task.CompletedTask;
    }
}
