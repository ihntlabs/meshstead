using System.Collections.Concurrent;
using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox
{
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
    /// A workspace's undo points, kept by the backend's workspace store (<see cref="IWorkspaceStore"/>), where nothing an agent runs can
    /// read, change or delete one. This decides when each is made, kept, put back and dropped, and under which hold of the workspace;
    /// the store only copies, puts back and removes. Nothing a command carries or prints is logged: the workspace key, the checkpoint
    /// state and exit codes only.
    /// </summary>
    sealed class Checkpoints(
        SandboxSettings settings,
        IWorkspaceStore store,
        WorkspaceMachines machines,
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
        /// <summary>The bound of a look at the undo points, and of dropping a "before undo" copy.</summary>
        private static readonly TimeSpan ShortStepTimeout = TimeSpan.FromSeconds(10);
        /// <summary>The bound of removing the archives of a delete-checkpoints call (up to 500 names).</summary>
        private static readonly TimeSpan DeleteStepTimeout = TimeSpan.FromSeconds(30);

        /// <summary>The age in minutes past which a snapshot that prunes drops an undo point.</summary>
        private int MaxAgeMinutes => settings.CheckpointDays * 24 * 60;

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
                await store.EnsureAsync(workspace, untilBudget.Token);
                var wait = Min(TimeSpan.FromSeconds(settings.CheckpointWaitSeconds), Left());
                var state = await machines.ExclusiveAsync(workspace, wait, async quiet =>
                {
                    await delays.BeforeSnapshotAsync().WaitAsync(untilBudget.Token);
                    var limit = Min(TimeSpan.FromSeconds(settings.CheckpointSeconds), Left());
                    if (limit <= TimeSpan.Zero)
                    {
                        log.LogWarning("Checkpoint in {Workspace}: no time left to make it", workspace);
                        return CheckpointState.Failed;
                    }
                    var snapshot = await store.SnapshotAsync(workspace, id, replace: false, settings.KeepCheckpoints, MaxAgeMinutes, limit, ct);
                    switch (snapshot.Outcome)
                    {
                        case SnapshotOutcome.AlreadyThere:
                            return CheckpointState.Existing;
                        case SnapshotOutcome.Made:
                            // The snapshot pruned: any other checkpoint this process knew of may be gone.
                            foreach (var known in _known.Keys.Where(k => k.Workspace == workspace && k.Id != id)) _known.TryRemove(known, out _);
                            return quiet ? CheckpointState.Created : CheckpointState.CreatedWhileBusy;
                        case SnapshotOutcome.TimedOut:
                            log.LogWarning("Checkpoint in {Workspace}: the snapshot ran out of time", workspace);
                            return CheckpointState.Failed;
                        default:
                            log.LogWarning("Checkpoint in {Workspace}: the snapshot failed, exit {ExitCode}", workspace, snapshot.ExitCode);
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
        /// once the restore has started (deleted outside this process in the moment between), the machine has already been
        /// removed (or stopped), but the workspace's files are as they were (and the "before undo" copy it wrote is dropped). Removes
        /// the workspace's machine first (ending whatever runs in it, without waiting); a person's kept machine is stopped
        /// instead, and starts again at the next command with what was installed in it (<see cref="WorkspaceMachines.PreemptAsync"/>).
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
                if (!await store.HasAsync(workspace, id, ShortStepTimeout, ct)) return false;
                return await machines.PreemptAsync(workspace, async () =>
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
                        var saved = await store.SnapshotAsync(workspace, CheckpointId.BeforeUndoOf(id), replace: replaceCopy, keep: 0, MaxAgeMinutes,
                            RestoreStepTimeout, CancellationToken.None);
                        if (saved.Outcome is not (SnapshotOutcome.Made or SnapshotOutcome.AlreadyThere))
                        {
                            log.LogError("Restore in {Workspace}: the before-undo snapshot failed, exit {ExitCode}", workspace, saved.ExitCode);
                            throw new CheckpointFailedException(NothingRestored);
                        }
                        copied = saved.Outcome == SnapshotOutcome.Made;
                    }
                    await delays.BeforeRestoreAsync();
                    emptying = true;
                    var restored = await store.RestoreAsync(workspace, id, RestoreStepTimeout);
                    if (restored.Outcome == RestoreOutcome.NotThere)
                    {
                        if (copied) await DropAsync(workspace, CheckpointId.BeforeUndoOf(id));
                        return false;
                    }
                    if (restored.Outcome != RestoreOutcome.Restored)
                    {
                        log.LogError("Restore in {Workspace}: unpacking failed, exit {ExitCode}", workspace, restored.ExitCode);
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
        /// Removes the named checkpoints from the workspace's undo points, as a snapshot is made, and forgets them
        /// (<see cref="_known"/>), so the next change that asks for one makes it again. Nothing is made for a workspace with
        /// no storage. A name that is not there is not an error. Held beside the workspace's other exclusives and preempts, so it
        /// never lands in the middle of a restore reading the archive it deletes. Every id is checked here as well as by the API.
        /// Throws when the removal fails or does not finish: some of the checkpoints may then be gone.
        /// </summary>
        public async Task DeleteAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct)
        {
            foreach (var id in ids) Check(id);
            if (ids.Count == 0) return;
            // Commands in flight are not waited for: removing archives touches nothing they use.
            await machines.ExclusiveAsync(workspace, TimeSpan.Zero, async _ =>
            {
                // The removal reaches both the workspace and its undo points: with either missing it would make it.
                if (!await store.HasStorageAsync(workspace, ct)) return 0;
                int exit;
                try
                {
                    exit = await store.DeleteCheckpointsAsync(workspace, ids, DeleteStepTimeout, ct);
                }
                finally
                {
                    // Forgotten whatever became of the removal: a checkpoint it removed must not be called existing.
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
                var exit = await store.DeleteCheckpointsAsync(workspace, [name], ShortStepTimeout, CancellationToken.None);
                if (exit != 0) log.LogWarning("Restore in {Workspace}: could not drop a before-undo copy, exit {ExitCode}", workspace, exit);
            }
            catch (Exception e)
            {
                log.LogWarning("Restore in {Workspace}: could not drop a before-undo copy: {ExceptionType}", workspace, e.GetType().Name);
            }
        }

        /// <summary>See <see cref="Containers.ContainerWorkspaceStore.PresenceOf"/>: how the container store reads its look at an undo point.</summary>
        internal static bool PresenceOf(int exit) => Containers.ContainerWorkspaceStore.PresenceOf(exit);

        /// <summary>The second layer: the API has checked the id already, and only a valid one ever reaches the store.</summary>
        private static void Check(string id)
        {
            if (!CheckpointId.IsValid(id)) throw new ArgumentException("That is not a checkpoint id.", nameof(id));
        }

        private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
    }
}

namespace Meshstead.Sandbox.Containers
{
    /// <summary>
    /// The one call that makes a checkpoint helper, through the profile file (<see cref="ProfileFile.CreateContainerAsync"/>), with the
    /// helper's own flags for the key (<see cref="HelperFlags.For"/>), built here: it takes no parameters of anyone else's.
    /// <see cref="ContainerWorkspaceStore"/> calls it; <paramref name="name"/> is the helper's name, for removing one the engine may have
    /// made without answering. It stays in this file while the layout row that pins every container-making call by file name
    /// (<c>SealLayoutTests.only_the_profile_file_creates_containers</c>) names this file; the renames move the call and the pin together.
    /// </summary>
    static class HelperContainers
    {
        internal static Task<CreateContainerResponse> CreateAsync(HelperFlags helper, IDockerClient docker, string workspace, HelperAccess access,
            IReadOnlyList<string> argv, CancellationToken ct, out string name)
        {
            var parameters = helper.For(workspace, access, argv);
            name = parameters.Name!;
            return helper.Profile.CreateContainerAsync(docker, parameters, ct);
        }
    }
}
