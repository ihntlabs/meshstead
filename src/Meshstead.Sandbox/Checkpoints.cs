using System.Collections.Concurrent;
using System.Globalization;
using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// A restore that did not happen, or did not finish. Its message is one of the fixed texts on <see cref="Checkpoints"/>
/// (at most naming the checkpoint id, which is checked), so the API may pass it on; it carries no cause.
/// <see cref="HalfRestored"/>: unpacking started and did not finish, so the workspace's files were changed.
/// </summary>
sealed class CheckpointFailedException(string message, bool halfRestored = false) : Exception(message)
{
    public bool HalfRestored { get; } = halfRestored;
}

/// <summary>
/// A workspace's undo points. Each is <c>/checkpoints/&lt;id&gt;.tar.gz</c> in the workspace's own checkpoint volume
/// (<see cref="SandboxNames.CheckpointVolume"/>), which only a helper container (<see cref="HelperFlags"/>) ever mounts:
/// nothing an agent runs can read, change or delete one. A whole copy made with <c>tar</c>, not a shadow git store,
/// because a workspace may hold git repositories of its own, which such a store would record as links, not contents.
/// Every file operation here is a helper's fixed command; the sandbox service opens no workspace file itself. Nothing a
/// command carries or prints is logged: the workspace key, the checkpoint state and exit codes only.
/// </summary>
sealed class Checkpoints(
    IDockerClient docker,
    SandboxSettings settings,
    HelperFlags helper,
    WorkspaceContainers containers,
    IRunnerDelays delays,
    TimeProvider time,
    ILogger log)
{
    public const string NothingRestored = "The checkpoint could not be restored; the workspace's files were not changed.";
    /// <summary>Unpacking started and did not finish. The workspace is half restored; the archive itself is unchanged.</summary>
    public static string RestoreIncomplete(string id) => id.StartsWith("undo-", StringComparison.Ordinal)
        // Restoring an undo point takes no copy of its own, so the way forward is the same restore again.
        ? $"The checkpoint was only partly put back: the workspace is half restored. No copy of it was kept; restore {id} again to finish it."
        : $"The checkpoint was only partly put back: the workspace is half restored. Its state from before this restore is kept as checkpoint {CheckpointId.BeforeUndoOf(id)}; restore that to go back.";

    /// <summary>The bound of each of a restore's two steps (the "before undo" copy, then emptying and unpacking).</summary>
    private static readonly TimeSpan RestoreStepTimeout = TimeSpan.FromSeconds(75);
    /// <summary>The bound of a look at the checkpoint volume, and of clearing a snapshot's partial file.</summary>
    private static readonly TimeSpan ShortStepTimeout = TimeSpan.FromSeconds(10);
    /// <summary>The bound of removing the archives of a delete-checkpoints call (up to 500 names).</summary>
    private static readonly TimeSpan DeleteStepTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The snapshot script's answer when the checkpoint is already there; the restore script's when it is not.</summary>
    private const int AlreadyThere = 3, NotThere = 3;

    /// <summary>
    /// <c>$1</c> the checkpoint's name, <c>$2</c> <c>new</c> (keep one that exists) or <c>replace</c>, <c>$3</c> how many
    /// to keep (0: prune nothing), <c>$4</c> the age in minutes past which one is dropped. A partial file left by a
    /// snapshot that was stopped is cleared first. tar's exit 1 is "a file changed as it was read", which a snapshot
    /// taken beside a running command may see; the archive is still whole.
    /// </summary>
    private const string SnapshotScript = """
        cd /checkpoints || exit 2
        if [ "$2" = new ] && [ -f "$1.tar.gz" ]; then exit 3; fi
        rm -f -- ./*.partial
        tar --numeric-owner -C /workspace -cpzf "$1.tar.gz.partial" .
        if [ $? -gt 1 ]; then rm -f -- "$1.tar.gz.partial"; exit 1; fi
        mv -f -- "$1.tar.gz.partial" "$1.tar.gz" || { rm -f -- "$1.tar.gz.partial"; exit 1; }
        if [ "$3" -gt 0 ]; then
          find . -maxdepth 1 -name '*.tar.gz' -mmin "+$4" -delete
          find . -maxdepth 1 -name '*.tar.gz' -printf '%T@ %f\n' | sort -rn | tail -n "+$(($3 + 1))" | cut -d ' ' -f 2 | xargs -r rm -f --
        fi
        exit 0
        """;

    /// <summary><c>$1</c> the checkpoint's name. Empties the workspace, then unpacks it with owners and modes as they were.</summary>
    private const string RestoreScript = """
        [ -f "/checkpoints/$1.tar.gz" ] || exit 3
        find /workspace -mindepth 1 -delete || exit 1
        exec tar --numeric-owner -C /workspace -xpzf "/checkpoints/$1.tar.gz"
        """;

    /// <summary>
    /// Checkpoints this process made or found, so a turn's later changes do not each start a helper. Dropped for a
    /// workspace whenever a snapshot there prunes, which is the only thing that deletes a checkpoint.
    /// </summary>
    private readonly ConcurrentDictionary<(string Workspace, string Id), byte> _known = new();

    /// <summary>
    /// Makes checkpoint <paramref name="id"/> unless it exists. Must be called before the calling command is counted in
    /// flight, or it waits on that command. Everything here counts against <paramref name="budget"/>: waiting at most
    /// <see cref="SandboxSettings.CheckpointWaitSeconds"/> for other commands in the workspace (then snapshotting
    /// anyway, as <see cref="CheckpointState.CreatedWhileBusy"/>), and the snapshot itself, given the smaller of
    /// <see cref="SandboxSettings.CheckpointSeconds"/> and what is left. Throws only when <paramref name="ct"/> is
    /// cancelled; any other failure is <see cref="CheckpointState.Failed"/>, and the command still runs.
    /// </summary>
    public async Task<CheckpointState> EnsureAsync(string workspace, string id, TimeSpan budget, CancellationToken ct)
    {
        Check(id);
        if (_known.ContainsKey((workspace, id))) return CheckpointState.Existing;
        if (budget <= TimeSpan.Zero)
        {
            log.LogWarning("Checkpoint in {Workspace}: no time left to make it", workspace);
            return CheckpointState.Failed;
        }

        var start = time.GetTimestamp();
        TimeSpan Left() => budget - time.GetElapsedTime(start);
        using var deadline = new CancellationTokenSource(budget, time);
        using var untilBudget = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            await PrepareVolumesAsync(workspace, untilBudget.Token);
            var wait = Min(TimeSpan.FromSeconds(settings.CheckpointWaitSeconds), Left());
            var state = await containers.ExclusiveAsync(workspace, wait, async quiet =>
            {
                await delays.BeforeSnapshotAsync().WaitAsync(untilBudget.Token);
                var limit = Min(TimeSpan.FromSeconds(settings.CheckpointSeconds), Left());
                if (limit <= TimeSpan.Zero)
                {
                    log.LogWarning("Checkpoint in {Workspace}: no time left to make it", workspace);
                    return CheckpointState.Failed;
                }
                var exit = await SnapshotAsync(workspace, id, replace: false, settings.KeepCheckpoints, limit, ct);
                switch (exit)
                {
                    case AlreadyThere:
                        return CheckpointState.Existing;
                    case 0:
                        // The snapshot pruned: any other checkpoint this process knew of may be gone.
                        foreach (var known in _known.Keys.Where(k => k.Workspace == workspace && k.Id != id)) _known.TryRemove(known, out _);
                        return quiet ? CheckpointState.Created : CheckpointState.CreatedWhileBusy;
                    case null:
                        log.LogWarning("Checkpoint in {Workspace}: the snapshot ran out of time", workspace);
                        return CheckpointState.Failed;
                    default:
                        log.LogWarning("Checkpoint in {Workspace}: the snapshot failed, exit {ExitCode}", workspace, exit);
                        return CheckpointState.Failed;
                }
            }, untilBudget.Token);
            if (state != CheckpointState.Failed) _known[(workspace, id)] = 0;
            log.LogInformation("Checkpoint in {Workspace}: {State}", workspace, state);
            return state;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            log.LogWarning("Checkpoint in {Workspace}: the request's time ran out before it was made", workspace);
            return CheckpointState.Failed;
        }
        catch (Exception e)
        {
            log.LogWarning("Checkpoint in {Workspace} failed: {ExceptionType}", workspace, e.GetType().Name);
            return CheckpointState.Failed;
        }
    }

    /// <summary>
    /// Puts the workspace back as it was at checkpoint <paramref name="id"/>. False when there is no such checkpoint:
    /// having touched nothing when that is seen before the restore starts, which is the usual case. When it is gone only
    /// once the restore has started (deleted outside this process in the moment between), the container has already been
    /// removed (or stopped), but the workspace's files are as they were (and the "before undo" copy it wrote is dropped). Removes
    /// the workspace's container first (ending whatever runs in it, without waiting); a person's kept machine is stopped
    /// instead, and starts again at the next command with what was installed in it (<see cref="WorkspaceContainers.PreemptAsync"/>).
    /// <paramref name="ct"/> is honoured up to then; from there the restore runs to its end, so a caller that gave up
    /// cannot leave the files half restored. Unless <paramref name="id"/> is itself an undo point, the present state is
    /// first saved as <see cref="CheckpointId.BeforeUndoOf"/>, which a redo restores; when that fails nothing is
    /// deleted. A copy that is already there is kept unless <paramref name="replaceCopy"/> asks for it to be replaced:
    /// it may have been left by an undo of this checkpoint that did not finish, and hold the way back from it. Restoring an undo point drops it once the restore has worked; a restore
    /// that changed nothing drops the copy it wrote. Failures throw <see cref="CheckpointFailedException"/>, marked
    /// <see cref="CheckpointFailedException.HalfRestored"/> when the files were changed.
    /// </summary>
    public async Task<bool> RestoreAsync(string workspace, string id, bool replaceCopy, CancellationToken ct)
    {
        Check(id);
        ct.ThrowIfCancellationRequested();
        var committed = false;
        var emptying = false;
        // Set when this restore wrote the "before undo" copy, not when it found one kept by an earlier restore.
        var copied = false;
        try
        {
            if (!await HasAsync(workspace, id, ct)) return false;
            return await containers.PreemptAsync(workspace, async () =>
            {
                ct.ThrowIfCancellationRequested();
                committed = true;
                if (!id.StartsWith("undo-", StringComparison.Ordinal))
                {
                    await delays.BeforeSnapshotAsync();
                    // A copy already there may have been kept by an undo of this checkpoint that did not finish: it holds the
                    // state from before that undo, and is the only way back to it. It is replaced only when the caller asks
                    // (the core does when its records show no such undo, so a leftover is never trusted). A redo drops it
                    // once used, and a restore that changed nothing drops the copy it wrote.
                    var saved = await SnapshotAsync(workspace, CheckpointId.BeforeUndoOf(id), replace: replaceCopy, keep: 0, RestoreStepTimeout,
                        CancellationToken.None);
                    if (saved != 0 && saved != AlreadyThere)
                    {
                        log.LogError("Restore in {Workspace}: the before-undo snapshot failed, exit {ExitCode}", workspace, saved);
                        throw new CheckpointFailedException(NothingRestored);
                    }
                    copied = saved == 0;
                }
                await delays.BeforeRestoreAsync();
                emptying = true;
                var restored = await RunHelperAsync(workspace, HelperAccess.Restore, ["sh", "-c", RestoreScript, "sh", id],
                    RestoreStepTimeout, CancellationToken.None);
                if (restored == NotThere)
                {
                    if (copied) await DropAsync(workspace, CheckpointId.BeforeUndoOf(id));
                    return false;
                }
                if (restored != 0)
                {
                    log.LogError("Restore in {Workspace}: unpacking failed, exit {ExitCode}", workspace, restored);
                    throw new CheckpointFailedException(RestoreIncomplete(id), halfRestored: true);
                }
                // A redo: the copy has done its work. Kept, it would be found by the next undo of this checkpoint in place
                // of the state that undo should save.
                if (id.StartsWith("undo-", StringComparison.Ordinal)) await DropAsync(workspace, id);
                return true;
            }, ct, keepMachine: true);
        }
        catch (CheckpointFailedException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!committed && ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            // The engine's own text may say anything; the caller gets a fixed one.
            log.LogError("Restore in {Workspace} failed: {ExceptionType}", workspace, e.GetType().Name);
            if (emptying) throw new CheckpointFailedException(RestoreIncomplete(id), halfRestored: true);
            // Nothing was restored, so the copy this restore wrote holds the files as they are: no way back is needed.
            if (copied) await DropAsync(workspace, CheckpointId.BeforeUndoOf(id));
            throw new CheckpointFailedException(NothingRestored);
        }
    }

    /// <summary>
    /// Removes the named checkpoints from the workspace's checkpoint volume, through a helper as a snapshot is, and forgets
    /// them (<see cref="_known"/>), so the next change that asks for one makes it again. Nothing is made for a workspace with
    /// no volumes. A name that is not there is not an error. Held beside the workspace's other exclusives and preempts, so it
    /// never lands in the middle of a restore reading the archive it deletes. Every id is checked here as well as by the API.
    /// Throws when the helper fails or does not finish: some of the checkpoints may then be gone.
    /// </summary>
    public async Task DeleteAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct)
    {
        foreach (var id in ids) Check(id);
        if (ids.Count == 0) return;
        // Commands in flight are not waited for: removing archives touches nothing they use.
        await containers.ExclusiveAsync(workspace, TimeSpan.Zero, async _ =>
        {
            // The helper mounts both volumes (the workspace's read-only): with either missing it would make it.
            if (!await containers.VolumeExistsAsync(SandboxNames.CheckpointVolume(settings.Prefix, workspace), ct)
                || !await containers.VolumeExistsAsync(SandboxNames.WorkspaceVolume(settings.Prefix, workspace), ct))
                return 0;
            List<string> argv = ["rm", "-f", "--", .. ids.Distinct().Select(id => $"{HelperFlags.CheckpointsPath}/{id}.tar.gz")];
            int exit;
            try
            {
                exit = await RunHelperAsync(workspace, HelperAccess.Snapshot, argv, DeleteStepTimeout, ct);
            }
            finally
            {
                // Forgotten whatever became of the helper: a checkpoint it removed must not be called existing.
                foreach (var id in ids) _known.TryRemove((workspace, id), out byte _);
            }
            if (exit != 0)
            {
                log.LogError("Delete of checkpoints in {Workspace} failed, exit {ExitCode}", workspace, exit);
                throw new InvalidOperationException($"Removing the checkpoints exited {exit}.");
            }
            log.LogInformation("Deleted {Count} checkpoints in {Workspace}", ids.Count, workspace);
            return 0;
        }, ct);
    }

    /// <summary>Forgets every checkpoint this process knew in the workspace: for a workspace that was deleted.</summary>
    public void Forget(string workspace)
    {
        foreach (var known in _known.Keys.Where(k => k.Workspace == workspace)) _known.TryRemove(known, out _);
    }

    /// <summary>Deletes a "before undo" copy. A failure is logged and does not fail the restore it follows.</summary>
    private async Task DropAsync(string workspace, string name)
    {
        try
        {
            var exit = await RunHelperAsync(workspace, HelperAccess.Snapshot, ["rm", "-f", "--", $"{HelperFlags.CheckpointsPath}/{name}.tar.gz"],
                ShortStepTimeout, CancellationToken.None);
            if (exit != 0) log.LogWarning("Restore in {Workspace}: could not drop a before-undo copy, exit {ExitCode}", workspace, exit);
        }
        catch (Exception e)
        {
            log.LogWarning("Restore in {Workspace}: could not drop a before-undo copy: {ExceptionType}", workspace, e.GetType().Name);
        }
    }

    /// <summary>Whether the checkpoint is there, looked at without making a volume or touching the workspace.</summary>
    private async Task<bool> HasAsync(string workspace, string id, CancellationToken ct)
    {
        if (!await containers.VolumeExistsAsync(SandboxNames.CheckpointVolume(settings.Prefix, workspace), ct)) return false;
        return PresenceOf(await RunHelperAsync(workspace, HelperAccess.Look, ["test", "-f", $"{HelperFlags.CheckpointsPath}/{id}.tar.gz"],
            ShortStepTimeout, ct));
    }

    /// <summary>
    /// The helper's <c>test -f</c>: 0 there, 1 not there. Anything else is a fault, never an absence: to the core a checkpoint
    /// called absent is gone for good (a redo then records its way back as lost), so a helper that couldn't look throws, and
    /// the restore fails as nothing restored.
    /// </summary>
    internal static bool PresenceOf(int exit) => exit switch
    {
        0 => true,
        1 => false,
        _ => throw new InvalidOperationException($"The look at the checkpoint volume exited {exit}."),
    };

    /// <summary>
    /// Both volumes, labelled as the workspace's, so a helper's mount never makes one unlabelled. A brand-new workspace
    /// volume may be mounted first by the helper: Podman (4.9 and 5.7) still gives it the image's ownership of
    /// /workspace, which <c>a_brand_new_workspace_first_seen_by_a_helper_stays_the_sandbox_users</c> checks.
    /// </summary>
    private async Task PrepareVolumesAsync(string workspace, CancellationToken ct)
    {
        await containers.EnsureVolumeAsync(SandboxNames.WorkspaceVolume(settings.Prefix, workspace), workspace, ct);
        await containers.EnsureVolumeAsync(SandboxNames.CheckpointVolume(settings.Prefix, workspace), workspace, ct);
    }

    /// <summary>The snapshot script's exit code, or null when it ran out of <paramref name="limit"/> (its partial file is then cleared).</summary>
    private async Task<int?> SnapshotAsync(string workspace, string name, bool replace, int keep, TimeSpan limit, CancellationToken ct)
    {
        var minutes = (settings.CheckpointDays * 24 * 60).ToString(CultureInfo.InvariantCulture);
        try
        {
            return await RunHelperAsync(workspace, HelperAccess.Snapshot,
                ["sh", "-c", SnapshotScript, "sh", name, replace ? "replace" : "new", keep.ToString(CultureInfo.InvariantCulture), minutes], limit, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try
            {
                await RunHelperAsync(workspace, HelperAccess.Snapshot, ["rm", "-f", "--", $"{HelperFlags.CheckpointsPath}/{name}.tar.gz.partial"],
                    ShortStepTimeout, CancellationToken.None);
            }
            catch (Exception e)
            {
                log.LogWarning("Checkpoint in {Workspace}: could not clear a partial snapshot: {ExceptionType}", workspace, e.GetType().Name);
            }
            return null;
        }
    }

    /// <summary>Runs one helper to its end and returns its exit code. The helper is removed whatever happens.</summary>
    private async Task<int> RunHelperAsync(string workspace, HelperAccess access, IReadOnlyList<string> argv, TimeSpan limit, CancellationToken ct)
    {
        using var bound = new CancellationTokenSource(limit, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);
        var parameters = helper.For(workspace, access, argv);
        string id;
        try
        {
            id = (await helper.Profile.CreateContainerAsync(docker, parameters, linked.Token)).ID;
        }
        catch (OperationCanceledException)
        {
            // The engine may have made it without answering.
            await RemoveHelperAsync(parameters.Name!, workspace);
            throw;
        }
        try
        {
            await docker.Containers.StartContainerAsync(id, new ContainerStartParameters(), linked.Token);
            var done = await docker.Containers.WaitContainerAsync(id, linked.Token);
            return (int)done.StatusCode;
        }
        finally
        {
            await RemoveHelperAsync(id, workspace);
        }
    }

    private async Task RemoveHelperAsync(string idOrName, string workspace)
    {
        try
        {
            if (!await containers.RemoveAsync(idOrName)) log.LogWarning("A checkpoint helper for {Workspace} was not removed", workspace);
        }
        catch (Exception e)
        {
            log.LogWarning("A checkpoint helper for {Workspace} was not removed: {ExceptionType}", workspace, e.GetType().Name);
        }
    }

    /// <summary>The second layer: the API has checked the id already, and only a valid one ever reaches a helper's argv.</summary>
    private static void Check(string id)
    {
        if (!CheckpointId.IsValid(id)) throw new ArgumentException("That is not a checkpoint id.", nameof(id));
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
