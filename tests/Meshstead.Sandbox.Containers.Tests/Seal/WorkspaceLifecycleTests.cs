// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Docker.DotNet;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// Protocol 2 on real rootless Podman: a workspace's usage, stopping it, deleting it and deleting some of its checkpoints.
/// The tests look at the engine through the fixture's own client, never through the runner under test.
/// </summary>
[Collection("podman")]
public sealed class WorkspaceLifecycleTests(PodmanFixture podman) : IAsyncLifetime
{
    private readonly string _prefix = podman.NewPrefix();
    private readonly string _key = PodmanFixture.NewKey();
    private ContainerSandboxRunner _runner = null!;

    public async ValueTask InitializeAsync() => _runner = await podman.StartRunnerAsync(_prefix);
    public async ValueTask DisposeAsync() => await podman.RemoveAllAsync(_prefix);

    private string WorkspaceVolume(string key) => SandboxNames.WorkspaceVolume(_prefix, key);
    private string CheckpointVolume(string key) => SandboxNames.CheckpointVolume(_prefix, key);

    [Fact]
    public async Task the_runner_reports_protocol_4()
    {
        var status = await _runner.StatusAsync(CancellationToken.None);
        status.Protocol.ShouldBe(4);
        status.Protocol.ShouldBe(SandboxProtocol.Current);
    }

    // ---- usage -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task usage_counts_regular_files_and_follows_no_link()
    {
        // Three files (3 + 5 + 2 = 10 bytes), a folder, and everything that is not a regular file: a link to a folder
        // outside the workspace, a link to a file outside it, a link to a folder inside, a link to a file inside, and a FIFO.
        // Counted by following links, this adds files and bytes.
        (await Bash("""
            mkdir d && printf 'aa\n' > a && printf 'bbbb\n' > d/b && printf 'c\n' > d/c
            ln -s /etc to-etc-folder && ln -s /etc/passwd to-etc-file && ln -s d to-d && ln -s a to-a && mkfifo fifo
            """)).ExitCode.ShouldBe(0);

        var usage = await _runner.UsageAsync(_key, CancellationToken.None);

        usage.ShouldBe(new WorkspaceUsage(3, 10, false));
    }

    [Fact]
    public async Task usage_of_a_workspace_never_used_is_zero_and_makes_no_volume()
    {
        var fresh = PodmanFixture.NewKey();

        (await _runner.UsageAsync(fresh, CancellationToken.None)).ShouldBe(new WorkspaceUsage(0, 0, false));

        (await VolumeExists(WorkspaceVolume(fresh))).ShouldBeFalse("asking for usage made the workspace volume");
        (await VolumeExists(CheckpointVolume(fresh))).ShouldBeFalse();
        (await ContainersOf(fresh)).ShouldBeEmpty("asking for usage made a container");

        // Control: a workspace that has files is counted, and its volume is there.
        (await Bash("printf 'x' > f")).ExitCode.ShouldBe(0);
        (await VolumeExists(WorkspaceVolume(_key))).ShouldBeTrue();
        (await _runner.UsageAsync(_key, CancellationToken.None)).ShouldBe(new WorkspaceUsage(1, 1, false));
    }

    [Fact]
    public async Task usage_stops_counting_at_the_cap_and_says_so()
    {
        var capped = await podman.StartRunnerAsync(_prefix, configure: s => s.FingerprintEntries = 10);
        // Ten entries: exactly the cap, so nothing is left out.
        (await Bash("for i in 1 2 3 4 5 6 7 8 9 10; do printf x > f$i; done")).ExitCode.ShouldBe(0);
        (await capped.UsageAsync(_key, CancellationToken.None)).ShouldBe(new WorkspaceUsage(10, 10, false));

        // An eleventh: the count stops at the cap and says it did.
        (await Bash("printf x > f11")).ExitCode.ShouldBe(0);
        (await capped.UsageAsync(_key, CancellationToken.None)).ShouldBe(new WorkspaceUsage(10, 10, true));

        // Control: the default cap counts all eleven.
        (await _runner.UsageAsync(_key, CancellationToken.None)).ShouldBe(new WorkspaceUsage(11, 11, false));
    }

    [Fact]
    public async Task usage_counts_nested_files_and_skips_a_folder_it_cannot_read()
    {
        (await Bash("""
            mkdir -p a/b/c locked && printf 'one' > a/b/c/deep && printf 'two' > a/b/mid && printf 'secret' > locked/hidden && printf 'top' > top
            chmod 000 locked
            """)).ExitCode.ShouldBe(0);

        var usage = await _runner.UsageAsync(_key, CancellationToken.None);

        // The folder that cannot be read is skipped, not fatal: what can be read is counted.
        usage.ShouldBe(new WorkspaceUsage(3, 9, false));
    }

    // ---- stop --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task stopping_removes_the_container_and_keeps_the_files()
    {
        (await Bash("printf 'still here' > kept.txt")).ExitCode.ShouldBe(0);
        (await ContainersOf(_key)).ShouldHaveSingleItem();

        await _runner.StopAsync(_key, CancellationToken.None);

        (await ContainersOf(_key)).ShouldBeEmpty();
        (await VolumeExists(WorkspaceVolume(_key))).ShouldBeTrue();
        // The design's restoring_brings_back_the_workspace_files, at the seal: the next command makes a new container on
        // the same volume and finds the file.
        (await Bash("cat kept.txt")).Stdout.ShouldBe("still here");
        (await ContainersOf(_key)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task stopping_a_workspace_with_no_container_is_fine()
    {
        await _runner.StopAsync(PodmanFixture.NewKey(), CancellationToken.None);   // never used
        (await Bash("true")).ExitCode.ShouldBe(0);
        await _runner.StopAsync(_key, CancellationToken.None);
        await _runner.StopAsync(_key, CancellationToken.None);
        (await ContainersOf(_key)).ShouldBeEmpty();
    }

    [Fact]
    public async Task stopping_ends_a_command_that_is_running()
    {
        using var stop = new CancellationTokenSource();
        var running = Bash("touch started; sleep 3040", seconds: 120, ct: stop.Token);
        await WaitForFileAsync("started");

        await _runner.StopAsync(_key, CancellationToken.None);

        var ended = await running.WaitAsync(TimeSpan.FromSeconds(30));
        (ended.End != RunEnd.Exited || ended.ExitCode != 0).ShouldBeTrue("the command ran to its end");
        (await ContainersOf(_key)).ShouldBeEmpty();
    }

    // ---- delete a workspace ------------------------------------------------------------------------------------

    [Fact]
    public async Task deleting_a_workspace_removes_its_container_and_both_volumes()
    {
        var other = PodmanFixture.NewKey();
        var checkpoint = NewId();
        (await Bash("printf 'mine' > f", checkpoint: checkpoint)).Checkpoint.ShouldBe(CheckpointState.Created);
        (await Bash("printf 'theirs' > f", key: other)).ExitCode.ShouldBe(0);
        (await ContainersOf(_key)).ShouldHaveSingleItem();
        (await VolumeExists(WorkspaceVolume(_key))).ShouldBeTrue();
        (await VolumeExists(CheckpointVolume(_key))).ShouldBeTrue();

        await _runner.DeleteWorkspaceAsync(_key, CancellationToken.None);

        (await ContainersOf(_key)).ShouldBeEmpty();
        (await VolumeExists(WorkspaceVolume(_key))).ShouldBeFalse();
        (await VolumeExists(CheckpointVolume(_key))).ShouldBeFalse();
        (await _runner.RestoreAsync(_key, checkpoint, CancellationToken.None)).ShouldBeFalse("a checkpoint outlived its workspace");
        (await _runner.UsageAsync(_key, CancellationToken.None)).ShouldBe(new WorkspaceUsage(0, 0, false));
        (await VolumeExists(WorkspaceVolume(_key))).ShouldBeFalse("looking at a deleted workspace made it again");

        // Control: a second workspace in the same service is untouched, container, volumes and files.
        (await ContainersOf(other)).ShouldHaveSingleItem();
        (await VolumeExists(WorkspaceVolume(other))).ShouldBeTrue();
        (await Bash("cat f", key: other)).Stdout.ShouldBe("theirs");
    }

    [Fact]
    public async Task deleting_a_workspace_twice_is_fine()
    {
        (await Bash("printf 'x' > f", checkpoint: NewId())).ExitCode.ShouldBe(0);

        await _runner.DeleteWorkspaceAsync(_key, CancellationToken.None);
        await _runner.DeleteWorkspaceAsync(_key, CancellationToken.None);

        // One that was never there, and one with only some of it there (a volume and no container, no checkpoint volume).
        await _runner.DeleteWorkspaceAsync(PodmanFixture.NewKey(), CancellationToken.None);
        var partial = PodmanFixture.NewKey();
        (await Bash("printf 'x' > f", key: partial)).ExitCode.ShouldBe(0);
        await _runner.StopAsync(partial, CancellationToken.None);
        (await VolumeExists(CheckpointVolume(partial))).ShouldBeFalse();
        await _runner.DeleteWorkspaceAsync(partial, CancellationToken.None);
        (await VolumeExists(WorkspaceVolume(partial))).ShouldBeFalse();
    }

    [Fact]
    public async Task deleting_waits_for_a_command_that_ends_within_the_remove_timeout()
    {
        var running = Bash("touch started; sleep 3; printf finished", seconds: 60);
        await WaitForFileAsync("started");

        await _runner.DeleteWorkspaceAsync(_key, CancellationToken.None);

        var ended = await running.WaitAsync(TimeSpan.FromSeconds(30));
        ended.End.ShouldBe(RunEnd.Exited);
        ended.ExitCode.ShouldBe(0, ended.Stderr);
        ended.Stdout.ShouldBe("finished");
        (await VolumeExists(WorkspaceVolume(_key))).ShouldBeFalse();
    }

    [Fact]
    public async Task deleting_ends_a_command_that_outlasts_the_remove_timeout()
    {
        using var stop = new CancellationTokenSource();
        var running = Bash("touch started; sleep 3041", seconds: 120, ct: stop.Token);
        await WaitForFileAsync("started");

        var clock = Stopwatch.StartNew();
        await _runner.DeleteWorkspaceAsync(_key, CancellationToken.None);
        clock.Stop();

        // It waited the whole timeout for it, then ended it.
        clock.Elapsed.ShouldBeGreaterThan(WorkspaceMachines.RemoveTimeout - TimeSpan.FromSeconds(1));
        clock.Elapsed.ShouldBeLessThan(WorkspaceMachines.RemoveTimeout + TimeSpan.FromSeconds(20));
        var ended = await running.WaitAsync(TimeSpan.FromSeconds(30));
        (ended.End != RunEnd.Exited || ended.ExitCode != 0).ShouldBeTrue("the command ran to its end");
        (await ContainersOf(_key)).ShouldBeEmpty();
        (await VolumeExists(WorkspaceVolume(_key))).ShouldBeFalse();
    }

    // ---- delete checkpoints ------------------------------------------------------------------------------------

    [Fact]
    public async Task deleted_checkpoints_cannot_be_restored()
    {
        await using var host = await podman.StartHostAsync(_prefix);
        var client = PodmanFixture.Client(host);
        var (gone, alsoGone, kept) = (NewId(), NewId(), NewId());
        // Each checkpoint is made before its command runs: kept holds the files as the second command left them.
        var step = 0;
        foreach (var id in new[] { gone, alsoGone, kept })
            (await RunThroughApi(client, $"printf step{++step} > f", id)).Checkpoint.ShouldBe(CheckpointState.Created);

        var deleted = await client.PostAsJsonAsync($"/v1/workspaces/{_key}/checkpoints/delete", new DeleteCheckpointsRequest([gone, alsoGone]));
        deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync());

        (await client.PostAsync($"/v1/workspaces/{_key}/checkpoints/{gone}/restore", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.PostAsync($"/v1/workspaces/{_key}/checkpoints/{alsoGone}/restore", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        // Control: one that was not named is still there, and restores.
        (await RunThroughApi(client, "printf changed > f")).ExitCode.ShouldBe(0);
        (await client.PostAsync($"/v1/workspaces/{_key}/checkpoints/{kept}/restore", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await RunThroughApi(client, "cat f")).Stdout.ShouldBe("step2");
    }

    [Fact]
    public async Task a_deleted_checkpoint_is_made_again_not_remembered()
    {
        await using var host = await podman.StartHostAsync(_prefix);
        var client = PodmanFixture.Client(host);
        var id = NewId();
        (await RunThroughApi(client, "printf one > f", id)).Checkpoint.ShouldBe(CheckpointState.Created);
        (await RunThroughApi(client, "printf two > f", id)).Checkpoint.ShouldBe(CheckpointState.Existing);

        (await client.PostAsJsonAsync($"/v1/workspaces/{_key}/checkpoints/delete", new DeleteCheckpointsRequest([id]))).StatusCode
            .ShouldBe(HttpStatusCode.NoContent);

        // The service must not go on saying "Existing" for a file that is gone: the next turn would have no undo point.
        (await RunThroughApi(client, "printf three > f", id)).Checkpoint.ShouldBe(CheckpointState.Created);
        (await client.PostAsync($"/v1/workspaces/{_key}/checkpoints/{id}/restore", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await RunThroughApi(client, "cat f")).Stdout.ShouldBe("two");
    }

    [Fact]
    public async Task deleting_checkpoints_waits_for_a_restore_that_is_reading_one()
    {
        var hold = new HoldRestore();
        var runner = await podman.StartRunnerAsync(_prefix, hold);
        var id = NewId();
        (await Bash("printf before > f", runner: runner)).ExitCode.ShouldBe(0);
        (await Bash("printf after > f", checkpoint: id, runner: runner)).Checkpoint.ShouldBe(CheckpointState.Created);

        // The restore is past its look at the archive and about to empty the workspace and unpack it.
        var restoring = runner.RestoreAsync(_key, id, CancellationToken.None);
        await hold.Reached.WaitAsync(TimeSpan.FromSeconds(30));
        var deleting = runner.DeleteCheckpointsAsync(_key, [id], CancellationToken.None);

        // The delete must not take the archive out from under it: it is still waiting after the time it needs.
        await Task.Delay(TimeSpan.FromSeconds(3));
        deleting.IsCompleted.ShouldBeFalse("the delete ran while a restore was reading the checkpoint");

        hold.Release();
        (await restoring.WaitAsync(TimeSpan.FromSeconds(60))).ShouldBeTrue();
        await deleting.WaitAsync(TimeSpan.FromSeconds(60));
        (await Bash("cat f", runner: runner)).Stdout.ShouldBe("before");
        // Control: once the restore is over the delete did its work.
        (await runner.RestoreAsync(_key, id, CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public async Task deleting_checkpoints_of_a_workspace_that_has_none_is_fine_and_makes_nothing()
    {
        var fresh = PodmanFixture.NewKey();
        await _runner.DeleteCheckpointsAsync(fresh, [NewId()], CancellationToken.None);   // no volumes at all
        (await VolumeExists(WorkspaceVolume(fresh))).ShouldBeFalse();
        (await VolumeExists(CheckpointVolume(fresh))).ShouldBeFalse();

        // Control: a workspace with checkpoints, deleting ids that are not among them, loses none.
        var made = NewId();
        (await Bash("printf x > f", checkpoint: made)).Checkpoint.ShouldBe(CheckpointState.Created);
        await _runner.DeleteCheckpointsAsync(_key, [NewId(), NewId()], CancellationToken.None);
        await _runner.DeleteCheckpointsAsync(_key, [], CancellationToken.None);
        (await _runner.RestoreAsync(_key, made, CancellationToken.None)).ShouldBeTrue();
    }

    // ---- helpers -----------------------------------------------------------------------------------------------

    private static string NewId() => CheckpointId.ForTurn(Guid.NewGuid());

    /// <summary>Stops a restore where it is about to empty the workspace, until released.</summary>
    private sealed class HoldRestore : IRunnerDelays
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Reached => _reached.Task;
        public void Release() => _release.TrySetResult();
        public Task BeforeContainerReadyAsync() => Task.CompletedTask;
        public Task BeforeSnapshotAsync() => Task.CompletedTask;
        public Task BeforeRestoreAsync()
        {
            _reached.TrySetResult();
            return _release.Task;
        }
    }

    private Task<RunResult> Bash(string command, string key = null, string checkpoint = null, int seconds = 30, CancellationToken ct = default,
        ContainerSandboxRunner runner = null) =>
        (runner ?? _runner).RunAsync(new RunSpec(key ?? _key, ["bash", "-lc", command], null, TimeSpan.FromSeconds(seconds), SandboxLimits.MaxOutputBytes, checkpoint), ct);

    private async Task<RunResult> RunThroughApi(HttpClient client, string command, string checkpoint = null)
    {
        var response = await client.PostAsJsonAsync($"/v1/workspaces/{_key}/runs", new RunRequest(command, null, 30, checkpoint));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<RunResult>())!;
    }

    /// <summary>Waits until the file exists in the workspace: the command that made it is running.</summary>
    private async Task WaitForFileAsync(string name)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if ((await Bash($"test -e {name}")).ExitCode == 0) return;
            await Task.Delay(100);
        }
        throw new TimeoutException($"{name} never appeared: the command did not start.");
    }

    private async Task<bool> VolumeExists(string name)
    {
        try
        {
            await podman.Docker.Volumes.InspectAsync(name);
            return true;
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    /// <summary>The workspace containers (not helpers) the engine holds for the key.</summary>
    private async Task<IList<string>> ContainersOf(string key)
    {
        var name = SandboxNames.Container(_prefix, key);
        var all = await podman.Docker.Containers.ListContainersAsync(new Docker.DotNet.Models.ContainersListParameters { All = true });
        return all.Where(c => c.Names.Any(n => n.TrimStart('/') == name)).Select(c => c.ID).ToList();
    }
}
