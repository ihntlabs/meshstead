using System.Net;
using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// One container per workspace, named from the key alone (<see cref="SandboxNames.Container"/>), with the key's own
/// volume (and, but for a scratch key, its own network socket's folder) as its mounts. No code path takes a container id
/// from anywhere but the key's own lookup under its lock (<see cref="UseAsync"/>, and <see cref="EnsureAsync"/> through it).
/// <para>
/// The key's network socket (<see cref="EgressSockets"/>) is made before its container is created, and closed only once
/// the container is confirmed gone and no new one can be made meanwhile: by an idle reap (under the key's lock) or a
/// workspace's delete (under its preempt's hold). A container this process did not make the socket for is never used:
/// it is replaced (see <see cref="EnsureLockedAsync"/>).
/// </para>
/// <para>
/// Per workspace key it keeps a lock (held while the container is looked at, made, replaced or removed), the number of
/// commands in flight, how many exclusives and preempts are holding new commands out, and the time of last use. A
/// command is counted in flight before the lock is let go, so a reap or a replacement can never land between "ensured"
/// and "running"; and a container with a command in flight is never replaced or reaped, except by
/// <see cref="PreemptAsync"/>.
/// </para>
/// </summary>
sealed class WorkspaceContainers(IDockerClient docker, SandboxSettings settings, SealFlags seal, EgressSockets egress, IRunnerDelays delays,
    TimeProvider time, ILogger log)
{
    /// <summary>
    /// A removal's own bound. Removal is cleanup that must happen even when the request that needed it was cancelled, so
    /// it does not take the request's token; it gets this fixed time instead, and gives up (logged) when the engine
    /// does not answer.
    /// </summary>
    public static readonly TimeSpan RemoveTimeout = TimeSpan.FromSeconds(10);

    public const string PreemptFailed = "The workspace's container could not be removed, so nothing was done in its place.";

    /// <summary>One entry per workspace key used since the service started (a few fields each; never removed, so a key always has one lock), except a scratch key's, which <see cref="ForgetScratch"/> drops once its workspace is gone.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Workspace> _workspaces = new(StringComparer.Ordinal);

    /// <summary>How many workspace keys have an entry (tests look at it).</summary>
    internal int TrackedWorkspaces => _workspaces.Count;

    /// <summary>
    /// Under the key's lock, makes sure the container is there and counts this command in flight; then, outside the
    /// lock, runs it. Commands in one workspace run side by side in its one container. Waiting for the lock or for an
    /// exclusive that holds new commands out counts against <paramref name="ct"/>; once <paramref name="run"/> has
    /// been called, <paramref name="ct"/> is its own business.
    /// </summary>
    public async Task<T> UseAsync<T>(string workspace, Func<string, Task<T>> run, CancellationToken ct)
    {
        var w = For(workspace);
        var id = await EnterAsync(workspace, w, ct);
        try
        {
            return await run(id);
        }
        finally
        {
            lock (w)
            {
                w.InFlight--;
                w.LastUse = time.GetUtcNow();
                if (w.InFlight == 0)
                {
                    w.Drained?.TrySetResult();
                    w.Drained = null;
                }
            }
        }
    }

    /// <summary>The id of the workspace's running container, creating and starting it when there is none. A use with no command.</summary>
    public Task<string> EnsureAsync(string workspace, CancellationToken ct) => UseAsync(workspace, id => Task.FromResult(id), ct);

    /// <summary>
    /// For a checkpoint. From the moment it is called it holds new commands out (so a stream of new commands cannot
    /// starve it), waits at most <paramref name="wait"/> for the commands already in flight, then runs
    /// <paramref name="work"/> with whether they had all ended. Commands held out start when it returns. Exclusives and
    /// preempts of one workspace run one at a time. A caller must not itself be counted in flight in the workspace,
    /// or it waits on itself.
    /// </summary>
    public async Task<T> ExclusiveAsync<T>(string workspace, TimeSpan wait, Func<bool, Task<T>> work, CancellationToken ct)
    {
        var w = For(workspace);
        var start = time.GetTimestamp();
        HoldOut(w);
        try
        {
            await w.Exclusive.WaitAsync(ct);
            try
            {
                // A command getting ready at this moment either was counted already (it is waited for) or, when it
                // goes to count itself, sees the hold and waits.
                Task drained;
                lock (w) drained = w.InFlight == 0 ? Task.CompletedTask : (w.Drained ??= NewSignal()).Task;
                return await work(await EndsWithinAsync(drained, wait - time.GetElapsedTime(start), ct));
            }
            finally
            {
                w.Exclusive.Release();
            }
        }
        finally
        {
            LetIn(w);
        }
    }

    /// <summary>
    /// For a restore. Holds new commands out and does not wait for those in flight: it removes the workspace's
    /// container, which ends them (their calls answer as failed or timed out), then runs <paramref name="work"/> with
    /// no container there. Commands held out start, in a new container, when it returns. When the container cannot be
    /// confirmed gone (the engine does not answer the removal, or refuses it), <paramref name="work"/> is not run and
    /// this throws. With <paramref name="wait"/> (a delete's, not a restore's), the commands already in flight are first
    /// given up to that long to end by themselves (new ones are held out meanwhile, as for an exclusive), and the container
    /// is removed once they have, or the wait is out.
    /// </summary>
    public async Task<T> PreemptAsync<T>(string workspace, Func<Task<T>> work, CancellationToken ct, TimeSpan wait = default)
    {
        var w = For(workspace);
        HoldOut(w);
        try
        {
            await w.Exclusive.WaitAsync(ct);
            try
            {
                if (wait > TimeSpan.Zero)
                {
                    // The grace starts here, not when another exclusive or preempt that came first let go of the lock.
                    Task drained;
                    lock (w) drained = w.InFlight == 0 ? Task.CompletedTask : (w.Drained ??= NewSignal()).Task;
                    await EndsWithinAsync(drained, wait, ct);
                }
                await w.Container.WaitAsync(ct);
                try
                {
                    if (await InspectAsync(SandboxNames.Container(settings.Prefix, workspace), ct) is { } existing)
                    {
                        log.LogInformation("Removing the container for {Workspace}, ending what runs in it", workspace);
                        // The work (a restore) must never run while the old container could still write the volume.
                        if (!await RemoveAsync(existing.ID)) throw new InvalidOperationException(PreemptFailed);
                    }
                }
                finally
                {
                    w.Container.Release();
                }
                return await work();
            }
            finally
            {
                w.Exclusive.Release();
            }
        }
        finally
        {
            LetIn(w);
        }
    }

    /// <summary>
    /// Stops and removes every workspace container of this prefix with no command in flight, nothing holding it, and a
    /// last use older than <see cref="SandboxSettings.IdleSeconds"/>; returns how many. Never touches a helper, which
    /// may be mid-snapshot. Volumes stay.
    /// </summary>
    public async Task<int> ReapIdleAsync(CancellationToken ct)
    {
        var idle = TimeSpan.FromSeconds(settings.IdleSeconds);
        var reaped = 0;
        foreach (var container in await OwnedAsync(ct))
        {
            if (!Label(container, SealFlags.RoleLabel, SealFlags.WorkspaceRole)) continue;
            if (container.Labels.TryGetValue(SealFlags.WorkspaceLabel, out var key) is false || !WorkspaceKey.IsValid(key)) continue;

            var w = For(key);
            // Someone holds the lock: a command is getting ready in it, or it is being replaced. Either way, not idle.
            if (!await w.Container.WaitAsync(TimeSpan.Zero, ct)) continue;
            try
            {
                bool due;
                lock (w) due = w.InFlight == 0 && w.HoldingOut == 0 && time.GetUtcNow() - w.LastUse > idle;
                if (due && await TryRemoveAsync(container.ID, key))
                {
                    reaped++;
                    // Gone, and the key's lock is held: no new container binds the folder while it goes. The lock keeps this tidy;
                    // what keeps it safe is the use-time check in EnsureLockedAsync: a container made beside a closed socket (were the
                    // close ever outside the lock) answers 503 and is replaced at its next command, since its key has no socket.
                    await CloseSocketAsync(key);
                }
            }
            finally
            {
                w.Container.Release();
            }
        }
        if (reaped > 0) log.LogInformation("Reaped {Count} idle workspace containers", reaped);
        // A scratch workspace is meant to be gone with its run. When the run never came, its container has just gone idle; its
        // files (and those of any scratch key left without a container) go in this pass too.
        await SweepScratchVolumesAsync(ct, onlyStray: true);
        return reaped;
    }

    /// <summary>
    /// Removes every container labelled as this prefix's, workspace or helper, running or not. For the service's start
    /// only: the times of last use died with the previous process, so every such container is an orphan. One that
    /// cannot be removed is logged and left (it does not stop the service starting); the next start tries again, and a
    /// workspace container among them is replaced at its next use (its key has no socket of this process's) or reaped.
    /// Their sockets need no closing: the start's sweep (<see cref="EgressSockets.StartAsync"/>) has deleted every key's folder.
    /// </summary>
    public async Task ReapOrphansAsync(CancellationToken ct)
    {
        var removed = 0;
        foreach (var container in await OwnedAsync(ct))
        {
            var key = container.Labels.TryGetValue(SealFlags.WorkspaceLabel, out var label) && WorkspaceKey.IsValid(label) ? label : null;
            if (await TryRemoveAsync(container.ID, key)) removed++;
        }
        if (removed > 0) log.LogInformation("Removed {Count} containers left by an earlier start", removed);
        // No scratch run survives a restart: whatever it left, with a container or without one, goes.
        await SweepScratchVolumesAsync(ct, onlyStray: false);
    }

    /// <summary>The bound of removing one scratch workspace's two volumes.</summary>
    private static readonly TimeSpan ScratchVolumeTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Removes the volumes of this prefix that belong to a scratch workspace. <paramref name="onlyStray"/>: only those whose
    /// key has no container, nothing in flight and no one holding the key's lock (the idle reaper's pass; a volume with a
    /// container is its container's business). Otherwise every one (the start-up pass, when no key can be in use). A pass that
    /// fails is logged and does not stop the caller: the next one tries again.
    /// </summary>
    private async Task SweepScratchVolumesAsync(CancellationToken ct, bool onlyStray)
    {
        var removed = 0;
        try
        {
            foreach (var key in await ScratchVolumeKeysAsync(ct))
            {
                if (!onlyStray)
                {
                    if (await TryRemoveScratchVolumesAsync(key)) removed++;
                    continue;
                }
                var w = For(key);
                if (!await w.Container.WaitAsync(TimeSpan.Zero, ct)) continue;
                var swept = false;
                try
                {
                    bool busy;
                    lock (w) busy = w.InFlight > 0 || w.HoldingOut > 0;
                    if (busy || await InspectAsync(SandboxNames.Container(settings.Prefix, key), ct) is not null) continue;
                    swept = await TryRemoveScratchVolumesAsync(key);
                    if (swept) removed++;
                }
                finally
                {
                    w.Container.Release();
                }
                if (swept) ForgetScratch(key);
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Sweeping scratch volumes failed: {ExceptionType}", e.GetType().Name);
        }
        if (removed > 0) log.LogInformation("Removed the volumes of {Count} scratch workspaces", removed);
    }

    /// <summary>The scratch keys of the volumes this prefix owns (a volume's workspace label names its key).</summary>
    private async Task<IReadOnlyList<string>> ScratchVolumeKeysAsync(CancellationToken ct)
    {
        var listed = await docker.Volumes.ListAsync(new VolumesListParameters
        {
            Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["label"] = new Dictionary<string, bool> { [$"{SealFlags.OwnerLabel}={settings.Prefix}"] = true },
            },
        }, ct);
        return (listed.Volumes ?? [])
            .Where(v => v.Labels is not null
                && v.Labels.TryGetValue(SealFlags.OwnerLabel, out var owner) && owner == settings.Prefix
                && v.Labels.TryGetValue(SealFlags.WorkspaceLabel, out var key) && WorkspaceKey.IsScratch(key))
            .Select(v => v.Labels[SealFlags.WorkspaceLabel])
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Removes a scratch workspace's two volumes, each within <see cref="ScratchVolumeTimeout"/>. True when both are gone; a
    /// failure is logged (the key and the exception type) and left for the next pass.
    /// </summary>
    private async Task<bool> TryRemoveScratchVolumesAsync(string key)
    {
        try
        {
            using var bound = new CancellationTokenSource(ScratchVolumeTimeout, time);
            await RemoveVolumeAsync(SandboxNames.WorkspaceVolume(settings.Prefix, key), bound.Token);
            await RemoveVolumeAsync(SandboxNames.CheckpointVolume(settings.Prefix, key), bound.Token);
            return true;
        }
        catch (Exception e)
        {
            log.LogWarning("Could not remove the volumes of the scratch workspace {Workspace}: {ExceptionType}", key, e.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// Drops a scratch key's entry. A scratch key is used for one run and then deleted, so its lock has no later use; the
    /// table would otherwise gain an entry for every scratch run for the life of the process.
    /// </summary>
    public void ForgetScratch(string workspace)
    {
        if (WorkspaceKey.IsScratch(workspace)) _workspaces.TryRemove(workspace, out _);
    }

    /// <summary>
    /// One container of a reap pass: true only when it is confirmed gone. A removal the engine refuses or does not
    /// answer is logged (the workspace key and the exception type) and left for the next pass; it never stops the pass.
    /// </summary>
    private async Task<bool> TryRemoveAsync(string id, string? workspace)
    {
        try
        {
            if (await RemoveAsync(id)) return true;
            log.LogWarning("Could not remove the container for {Workspace}: the engine did not answer", workspace ?? "(no workspace)");
        }
        catch (Exception e)
        {
            log.LogWarning("Could not remove the container for {Workspace}: {ExceptionType}", workspace ?? "(no workspace)", e.GetType().Name);
        }
        return false;
    }

    private Workspace For(string workspace)
    {
        if (!WorkspaceKey.IsValid(workspace)) throw new ArgumentException("That is not a workspace key.", nameof(workspace));
        return _workspaces.GetOrAdd(workspace, _ => new Workspace());
    }

    /// <summary>Waits out any hold, then, under the key's lock, ensures the container and counts one more command in flight.</summary>
    private async Task<string> EnterAsync(string workspace, Workspace w, CancellationToken ct)
    {
        while (true)
        {
            Task? held;
            lock (w) held = w.HoldingOut > 0 ? w.Opened!.Task : null;
            if (held is not null)
            {
                await held.WaitAsync(ct);
                continue;
            }

            await delays.BeforeWorkspaceLockAsync().WaitAsync(ct);
            await w.Container.WaitAsync(ct);
            try
            {
                bool busy, holding;
                lock (w) (busy, holding) = (w.InFlight > 0, w.HoldingOut > 0);
                // A preempt may have come and gone with the lock between the check above and here, and be running its
                // work now: making a container on the volume then would run beside a restore. Wait for it instead.
                if (holding) continue;
                var id = await EnsureLockedAsync(workspace, busy, ct);
                lock (w)
                {
                    // An exclusive that came in while this command got ready goes first.
                    if (w.HoldingOut == 0)
                    {
                        w.InFlight++;
                        w.LastUse = time.GetUtcNow();
                        return id;
                    }
                }
            }
            finally
            {
                w.Container.Release();
            }
        }
    }

    /// <summary>
    /// Under the key's lock: the id of the workspace's running container, making it when there is none and replacing one
    /// that is stopped, differs from the seal (<see cref="SealFlags.Matches"/>), has a network socket folder this process
    /// has made no socket in or, with nothing in flight, uses more than half its pids. With commands in flight a running
    /// container that differs from the seal is not replaced (that would end them) and no new command is started in it.
    /// <para>
    /// The socket check is what makes the start's sweep safe: the sweep deletes every key's whole folder, and a container
    /// that outlived the start (its removal failed, or a later change keeps containers across a restart) still binds the
    /// folder that was deleted, so it could never reach a socket again. Such a container is replaced, never reused.
    /// </para>
    /// </summary>
    private async Task<string> EnsureLockedAsync(string workspace, bool busy, CancellationToken ct)
    {
        var name = SandboxNames.Container(settings.Prefix, workspace);

        var existing = await InspectAsync(name, ct);
        if (existing is not null)
        {
            var running = existing.State?.Running == true;
            var difference = !running ? "not running" : seal.Matches(existing, workspace) ? null : seal.Difference(existing, workspace);
            if (difference is null && SealFlags.HasNetworkSocket(workspace) && !egress.IsListening(workspace)) difference = "no network socket of this start";
            if (difference is not null && running && busy)
            {
                log.LogWarning("The container for {Workspace} differs from the seal ({Difference}) while commands run in it; starting nothing in it", workspace, difference);
                throw new InvalidOperationException("The workspace's container differs from the seal; it is replaced once its commands have ended.");
            }
            // With a command in flight, its processes count: a busy container is not a fork bomb's leftovers.
            if (difference is null && !busy && await OutOfProcessIdsAsync(existing.ID, ct)) difference = "out of process ids";
            if (difference is null) return existing.ID;
            log.LogWarning("Replacing the container for {Workspace}: {Difference}", workspace, difference);
            await RemoveAsync(existing.ID);
        }

        await EnsureVolumeAsync(SandboxNames.WorkspaceVolume(settings.Prefix, workspace), workspace, ct);
        // The socket first: the container binds its folder, which must be the one the service listens in.
        if (SealFlags.HasNetworkSocket(workspace)) await egress.EnsureAsync(workspace, ct);
        var created = await seal.Profile.CreateContainerAsync(docker, seal.For(workspace, await ImagePathAsync(ct)), ct);
        try
        {
            await docker.Containers.StartContainerAsync(created.ID, new ContainerStartParameters(), ct);
        }
        catch
        {
            await RemoveAsync(created.ID);
            throw;
        }
        log.LogInformation("Started the container for {Workspace}", workspace);
        return created.ID;
    }

    /// <summary>
    /// Closes the key's network socket and deletes its folder. Only once its container is confirmed gone, and while no new
    /// one can be made (under the key's lock, or a preempt's hold): a container still running would keep a bind to a
    /// deleted folder. A failure is logged and does not stop the caller: the next <see cref="EgressSockets.EnsureAsync"/>
    /// or the next start's sweep replaces what is left.
    /// </summary>
    public async Task CloseSocketAsync(string workspace)
    {
        if (!SealFlags.HasNetworkSocket(workspace)) return;
        try
        {
            await egress.CloseAsync(workspace);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Could not delete the network socket folder of {Workspace}: {ExceptionType}", workspace, e.GetType().Name);
        }
    }

    private static void HoldOut(Workspace w)
    {
        lock (w)
            if (w.HoldingOut++ == 0) w.Opened = NewSignal();
    }

    private void LetIn(Workspace w)
    {
        lock (w)
        {
            w.LastUse = time.GetUtcNow();
            if (--w.HoldingOut > 0) return;
            w.Opened!.TrySetResult();
            w.Opened = null;
        }
    }

    /// <summary>True when <paramref name="task"/> ends within <paramref name="wait"/>; false when the wait runs out first.</summary>
    private async Task<bool> EndsWithinAsync(Task task, TimeSpan wait, CancellationToken ct)
    {
        if (task.IsCompleted) return true;
        if (wait <= TimeSpan.Zero) return false;
        try
        {
            await task.WaitAsync(wait, time, ct);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Continuations run on the pool, never inside the <c>lock</c> that completes the signal.</summary>
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Every container, in any state, labelled with this prefix as its owner.</summary>
    private async Task<IList<ContainerListResponse>> OwnedAsync(CancellationToken ct)
    {
        var all = await docker.Containers.ListContainersAsync(new ContainersListParameters
        {
            All = true,
            Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["label"] = new Dictionary<string, bool> { [$"{SealFlags.OwnerLabel}={settings.Prefix}"] = true },
            },
        }, ct);
        // Checked again here: the filter is the engine's, and the owner must match exactly.
        return all.Where(c => Label(c, SealFlags.OwnerLabel, settings.Prefix)).ToList();
    }

    private static bool Label(ContainerListResponse container, string name, string value) =>
        container.Labels is not null && container.Labels.TryGetValue(name, out var actual) && actual == value;

    /// <summary>A workspace key's state. The fields are read and written under <c>lock (this)</c>.</summary>
    private sealed class Workspace
    {
        /// <summary>Held while the container is looked at, made, replaced or removed.</summary>
        public readonly SemaphoreSlim Container = new(1, 1);
        /// <summary>One exclusive or preempt at a time.</summary>
        public readonly SemaphoreSlim Exclusive = new(1, 1);
        public int InFlight;
        /// <summary>Exclusives and preempts called and not yet returned; new commands wait while it is above 0.</summary>
        public int HoldingOut;
        /// <summary>Set while <see cref="HoldingOut"/> is above 0; completes when it falls back to 0.</summary>
        public TaskCompletionSource? Opened;
        /// <summary>Set while an exclusive waits for the commands in flight; completes when they have all ended.</summary>
        public TaskCompletionSource? Drained;
        public DateTimeOffset LastUse = DateTimeOffset.MinValue;
    }

    /// <summary>Removes the container, ending whatever runs in it. The volume stays. Never takes longer than <see cref="RemoveTimeout"/>.</summary>
    /// <returns>True when the container is gone (removed, or already not there); false when the engine did not answer in time.</returns>
    public async Task<bool> RemoveAsync(string id)
    {
        using var bound = new CancellationTokenSource(RemoveTimeout, time);
        try
        {
            await docker.Containers.RemoveContainerAsync(id, new ContainerRemoveParameters { Force = true }, bound.Token);
            return true;
        }
        catch (DockerContainerNotFoundException)
        {
            return true;
        }
        catch (DockerApiException e)
        {
            // An engine may remove the container and then fail a clean-up step after it: Podman 5.7 on Ubuntu 26.04
            // answers 500 for the last container on its default network, whose rootless network process AppArmor will
            // not let it signal. What is promised here is that the container is gone, so ask the engine; only a
            // container it no longer has counts. Anything else is the error it was.
            if (!await GoneAsync(id, bound.Token)) throw;
            log.LogWarning("The engine answered {StatusCode} to removing container {ContainerId}, which is gone", (int)e.StatusCode, id[..Math.Min(12, id.Length)]);
            return true;
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested)
        {
            log.LogWarning("The engine did not remove container {ContainerId} within {Seconds} s", id[..Math.Min(12, id.Length)], RemoveTimeout.TotalSeconds);
            return false;
        }
    }

    /// <summary>True only when the engine says it has no such container; false when it has one or cannot say in time.</summary>
    private async Task<bool> GoneAsync(string id, CancellationToken bound)
    {
        try
        {
            await docker.Containers.InspectContainerAsync(id, bound);
            return false;
        }
        catch (DockerContainerNotFoundException)
        {
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// The fallback for a command that could not be stopped on its own (its process group killed, or none known):
    /// removes the container only when that command, counted in flight by <see cref="UseAsync"/>, is the only one in
    /// it, decided under the key's lock so no command can join in the meantime. With other commands in flight the
    /// container stays; a leftover runaway is caught by the pids check or the idle reap once the workspace is quiet.
    /// Waiting for the lock is bounded by <see cref="RemoveTimeout"/> (a lock held that long means a command is getting
    /// ready, so the workspace is not quiet).
    /// </summary>
    /// <returns>True when the container was removed.</returns>
    public async Task<bool> RemoveIfAloneAsync(string workspace, string id)
    {
        var w = For(workspace);
        if (!await w.Container.WaitAsync(RemoveTimeout))
        {
            log.LogWarning("The container for {Workspace} is busy; leaving it", workspace);
            return false;
        }
        try
        {
            int inFlight;
            lock (w) inFlight = w.InFlight;
            if (inFlight > 1)
            {
                log.LogWarning("Leaving the container for {Workspace}: {Others} other commands run in it", workspace, inFlight - 1);
                return false;
            }
            return await RemoveAsync(id);
        }
        finally
        {
            w.Container.Release();
        }
    }

    /// <summary>
    /// True when more than half the pids limit is in use between commands: what a fork bomb leaves behind, since its
    /// first shell returns at once and the bomb outlives its command, hovering just under the limit (it never falls far:
    /// each process that ends is replaced). Such a container is replaced, not reused; its files stay in the volume.
    /// </summary>
    private async Task<bool> OutOfProcessIdsAsync(string id, CancellationToken ct)
    {
        var stats = new LastStats();
        try
        {
            await docker.Containers.GetContainerStatsAsync(id, new ContainerStatsParameters { Stream = false, OneShot = true }, stats, ct);
        }
        catch (DockerApiException)
        {
            return false;
        }
        return stats.Value?.PidsStats?.Current is { } current && (long)current > settings.PidsLimit / 2;
    }

    private sealed class LastStats : IProgress<ContainerStatsResponse>
    {
        public ContainerStatsResponse? Value { get; private set; }
        public void Report(ContainerStatsResponse value) => Value = value;
    }

    private async Task<ContainerInspectResponse?> InspectAsync(string name, CancellationToken ct)
    {
        try
        {
            return await docker.Containers.InspectContainerAsync(name, ct);
        }
        catch (DockerContainerNotFoundException)
        {
            return null;
        }
    }

    /// <summary>True when the engine has a volume of that name.</summary>
    public async Task<bool> VolumeExistsAsync(string name, CancellationToken ct)
    {
        try
        {
            await docker.Volumes.InspectAsync(name, ct);
            return true;
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    /// <summary>
    /// Removes the named volume, whatever still mounts it (a helper left behind by a crash: the volume is going, so it goes
    /// too). A volume that is not there is not an error; anything else the engine refuses is thrown.
    /// </summary>
    public async Task RemoveVolumeAsync(string name, CancellationToken ct)
    {
        try
        {
            await docker.Volumes.RemoveAsync(name, force: true, ct);
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
        }
    }

    /// <summary>Makes the named volume, labelled as this prefix's and the workspace's, unless it exists.</summary>
    public async Task EnsureVolumeAsync(string name, string workspace, CancellationToken ct)
    {
        if (await VolumeExistsAsync(name, ct)) return;
        try
        {
            await docker.Volumes.CreateAsync(new VolumesCreateParameters
            {
                Name = name,
                Labels = new Dictionary<string, string> { [SealFlags.OwnerLabel] = settings.Prefix, [SealFlags.WorkspaceLabel] = workspace },
            }, ct);
        }
        catch (DockerApiException)
        {
            // Made at the same moment by another call: it exists, which is all that is needed. Podman answers 500, not
            // 409, to the loser of two creates of one name.
            if (!await VolumeExistsAsync(name, ct)) throw;
        }
    }

    /// <summary>The image's own <c>PATH=</c> entry, which the container's environment carries unchanged.</summary>
    private async Task<string> ImagePathAsync(CancellationToken ct)
    {
        var image = await docker.Images.InspectImageAsync(settings.Image, ct);
        return image.Config?.Env?.FirstOrDefault(e => e.StartsWith("PATH=", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("The sandbox image sets no PATH.");
    }
}
