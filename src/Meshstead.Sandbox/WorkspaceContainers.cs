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
/// The key's network socket (<see cref="EgressSockets"/>) is made before its container is created or started, and closed only
/// once the container is confirmed gone, or (a kept machine, <see cref="Persists"/>) confirmed stopped, and no new one can be
/// made or started meanwhile: by an idle reap or sleep (under the key's lock) or a workspace's delete (under its preempt's
/// hold). A running container this process did not make the socket for is never used: it is replaced (see
/// <see cref="EnsureLockedAsync"/>).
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
    public const string PreemptStopFailed = "The workspace's machine could not be stopped, so nothing was done in its place.";
    public const string RestartFailed = "The workspace's machine is out of process ids and could not be stopped to start it again.";
    public const string ImageChanged = "The sandbox's runtime image changed while the workspace's container was being made, so nothing was run.";

    /// <summary>How long a stopped machine's processes get to end on TERM before the engine KILLs them.</summary>
    private const int StopWaitSeconds = 5;
    /// <summary>A kept machine is restarted between commands only when fewer than this many process ids are left: a fork bomb's leftovers, not a server's threads.</summary>
    private const int PidsHeadroom = 64;
    private const long MiB = 1024 * 1024;

    /// <summary>One entry per workspace key used since the service started (a few fields each; never removed, so a key always has one lock), except a scratch key's, which <see cref="ForgetScratch"/> drops once its workspace is gone.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Workspace> _workspaces = new(StringComparer.Ordinal);

    private readonly MachineAdmission _admission = new(settings);

    /// <summary>How many workspace keys have an entry (tests look at it).</summary>
    internal int TrackedWorkspaces => _workspaces.Count;

    /// <summary>The memory sum check of running containers (<see cref="SandboxSettings.TotalMemoryMb"/>).</summary>
    internal MachineAdmission Admission => _admission;

    /// <summary>
    /// Whether the key's container is a kept machine (<see cref="SandboxSettings.KeepStopped"/>, a person's own workspace or a room's, never a
    /// scratch one): idle, it
    /// is stopped, not removed, and its next command starts it again with its writable layer; a restart of the service stops it
    /// and keeps it; a restore stops it. It is still replaced when its flags or its image differ, and removed when its workspace
    /// is deleted.
    /// </summary>
    public bool Persists(string key) => settings.KeepStopped && SealFlags.ProfileOf(key) != SealProfile.Sealed;

    /// <summary>
    /// The disk warning for <c>/status</c>: how many kept machines' writable layers, as measured when each last went to sleep
    /// (or at the service's start), are over <see cref="SandboxSettings.DiskWarnMb"/>. Null when none is.
    /// </summary>
    public string? DiskWarning()
    {
        var warn = settings.DiskWarnMb * MiB;
        var over = new List<long>();
        foreach (var w in _workspaces.Values)
            lock (w)
                if (w.LayerBytes is { } bytes && bytes > warn) over.Add(bytes);
        return over.Count == 0 ? null : DiskWarningText(over.Count, warn, over.Sum());
    }

    public static string DiskWarningText(int machines, long warnBytes, long totalBytes) =>
        $"{machines} machines use more than {Gigabytes(warnBytes)} GB of disk each ({Gigabytes(totalBytes)} GB in all). Deleting a chat deletes its machine; an undo keeps it.";

    private static string Gigabytes(long bytes) => (bytes / (1024.0 * MiB)).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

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
    /// <para>
    /// <paramref name="keepMachine"/> (a restore's): a kept machine (<see cref="Persists"/>) is stopped instead, which ends what
    /// runs in it just as surely, and <paramref name="work"/> runs only once inspect confirms it is not running; it starts again,
    /// with its writable layer, at the next command. All a restore needs is that nothing can write the volume. A key that is
    /// not kept is removed either way.
    /// </para>
    /// </summary>
    public async Task<T> PreemptAsync<T>(string workspace, Func<Task<T>> work, CancellationToken ct, TimeSpan wait = default, bool keepMachine = false)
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
                        // The work (a restore) must never run while the old container could still write the volume.
                        if (keepMachine && Persists(workspace))
                        {
                            log.LogInformation("Stopping the machine for {Workspace}, ending what runs in it", workspace);
                            if (!await StopConfirmedAsync(existing.ID, workspace)) throw new InvalidOperationException(PreemptStopFailed);
                            _admission.Release(workspace);
                        }
                        else
                        {
                            log.LogInformation("Removing the container for {Workspace}, ending what runs in it", workspace);
                            if (!await RemoveAsync(existing.ID)) throw new InvalidOperationException(PreemptFailed);
                            Gone(workspace, w);
                        }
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
    /// Every workspace container of this prefix with no command in flight, nothing holding it, and a last use older than
    /// <see cref="SandboxSettings.IdleSeconds"/> is, if it is a kept machine (<see cref="Persists"/>), put to sleep
    /// (<see cref="SleepAsync"/>) when it runs only its own init and forwarder (<see cref="IdleProcesses"/>) or its last use is
    /// older than <see cref="SandboxSettings.AwakeHours"/>, and removed when it is asleep under an old seal or image; any other
    /// is stopped and removed. Returns how many went to sleep or were removed. Never touches a helper, which may be
    /// mid-snapshot. Volumes stay.
    /// </summary>
    public async Task<int> ReapIdleAsync(CancellationToken ct)
    {
        var idle = TimeSpan.FromSeconds(settings.IdleSeconds);
        var awake = TimeSpan.FromHours(settings.AwakeHours);
        var reaped = 0;
        var image = ImageOfThisPass();
        var owned = await OwnedAsync(ct);
        foreach (var container in owned)
        {
            if (!Label(container, SealFlags.RoleLabel, SealFlags.WorkspaceRole)) continue;
            if (container.Labels.TryGetValue(SealFlags.WorkspaceLabel, out var key) is false || !WorkspaceKey.IsValid(key)) continue;

            var w = For(key);
            // Someone holds the lock: a command is getting ready in it, or it is being replaced. Either way, not idle.
            if (!await w.Container.WaitAsync(TimeSpan.Zero, ct)) continue;
            try
            {
                bool due;
                TimeSpan unused;
                lock (w)
                {
                    unused = time.GetUtcNow() - w.LastUse;
                    due = w.InFlight == 0 && w.HoldingOut == 0 && unused > idle;
                }
                if (!due) continue;
                if (Persists(key))
                {
                    if (await IdleMachineAsync(container, key, w, unused > awake, image, ct)) reaped++;
                    continue;
                }
                if (await TryRemoveAsync(container.ID, key))
                {
                    reaped++;
                    Gone(key, w);
                    // Gone, and the key's lock is held: no new container binds the folder while it goes. The lock keeps this tidy;
                    // what keeps it safe is the use-time check in EnsureLockedAsync: a container made beside a closed socket (were the
                    // close ever outside the lock) answers 503 and is replaced at its next command, since its key has no socket.
                    await CloseSocketAsync(key);
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                // One container the engine fails on (Podman answers 500 for one in the middle of its removal) is left for the
                // next pass; it never stops the others' sleep or reap, or the sweep after them.
                log.LogWarning("The idle pass skipped the container for {Workspace}: {ExceptionType}", key, e.GetType().Name);
            }
            finally
            {
                w.Container.Release();
            }
        }
        if (reaped > 0) log.LogInformation("Reaped {Count} idle workspace containers", reaped);
        await ReconcileAdmissionAsync(owned, ct);
        // A scratch workspace is meant to be gone with its run. When the run never came, its container has just gone idle; its
        // files (and those of any scratch key left without a container) go in this pass too.
        await SweepScratchVolumesAsync(ct, onlyStray: true);
        return reaped;
    }

    /// <summary>
    /// Releases the memory of every key the admission holds whose container is not running, as the engine says now: one whose
    /// removal timed out and that the engine finished later, one removed or stopped behind the service's back. Releases are
    /// otherwise made only by the paths that see a container go, so without this such a key would hold its memory until the
    /// service restarts. Each key is looked at under its lock, and only with nothing in flight and nothing holding it; one
    /// listed as running is left, and one the engine cannot be asked about is left for the next pass.
    /// </summary>
    private async Task ReconcileAdmissionAsync(IList<ContainerListResponse> owned, CancellationToken ct)
    {
        var running = owned.Where(c => c.State == "running").SelectMany(c => c.Names ?? []).Select(n => n.TrimStart('/')).ToHashSet(StringComparer.Ordinal);
        foreach (var key in _admission.Keys())
        {
            var name = SandboxNames.Container(settings.Prefix, key);
            if (running.Contains(name) || !WorkspaceKey.IsValid(key)) continue;
            var w = For(key);
            if (!await w.Container.WaitAsync(TimeSpan.Zero, ct)) continue;
            try
            {
                bool busy;
                lock (w) busy = w.InFlight > 0 || w.HoldingOut > 0;
                if (busy || await InspectAsync(name, ct) is { State.Running: true }) continue;
                _admission.Release(key);
                log.LogInformation("Released the memory of {Workspace}, whose container is not running", key);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("Could not look at the container for {Workspace}: {ExceptionType}", key, e.GetType().Name);
            }
            finally
            {
                w.Container.Release();
            }
        }
    }

    /// <summary>
    /// The idle pass for one kept machine that is due, under its key's lock. Asleep already (stopped, or never started, as the
    /// engine says now, not the list read before the lock): removed when it differs from the seal or the image (it would never
    /// be started again), and otherwise left; nothing it holds is reserved. Running: put to sleep when it runs only its own
    /// processes, or when <paramref name="pastAwake"/>.
    /// </summary>
    /// <returns>True when it went to sleep, or was removed.</returns>
    private async Task<bool> IdleMachineAsync(ContainerListResponse container, string key, Workspace w, bool pastAwake, CurrentImage image, CancellationToken ct)
    {
        if (container.State != "running")
        {
            // The list was read before this key's lock: decide on what the engine says now.
            if (await InspectAsync(container.ID, ct) is not { } asleep) return false;
            if (asleep.State?.Running == true) return pastAwake || await OnlyItsOwnProcessesAsync(container.ID, key, ct) ? await SleepAsync(container.ID, key, w) : false;
            _admission.Release(key);
            if (await KeptDifferenceAsync(asleep, key, FlagFor(key, asleep), image, ct) is not { } difference) return false;
            log.LogInformation("Removing the sleeping machine for {Workspace}: {Difference}", key, difference);
            if (!await TryRemoveAsync(container.ID, key)) return false;
            Gone(key, w);
            await CloseSocketAsync(key);
            return true;
        }
        if (!pastAwake && !await OnlyItsOwnProcessesAsync(container.ID, key, ct)) return false;
        return await SleepAsync(container.ID, key, w);
    }

    /// <summary>
    /// Puts a kept machine to sleep: stops it (<see cref="StopConfirmedAsync"/>) and, only when inspect confirms it is not running,
    /// closes its network socket, releases its memory and measures its writable layer (<see cref="Workspace.LayerBytes"/>).
    /// A stop that is not confirmed leaves all three; the next pass tries again. Under the key's lock.
    /// </summary>
    private async Task<bool> SleepAsync(string id, string key, Workspace w)
    {
        if (!await StopConfirmedAsync(id, key)) return false;
        // Stopped, and the key's lock is held: nothing binds the folder until the next start, which makes the socket again first.
        await CloseSocketAsync(key);
        _admission.Release(key);
        var name = SandboxNames.Container(settings.Prefix, key);
        // A measurement that fails keeps the last good one: the warning must not vanish when the engine is busiest.
        if ((await LayerBytesAsync([name])).TryGetValue(name, out var layer)) lock (w) w.LayerBytes = layer;
        log.LogInformation("The machine for {Workspace} went to sleep", key);
        return true;
    }

    /// <summary>
    /// Stops the container, giving its processes <see cref="StopWaitSeconds"/> to end on TERM, within <see cref="RemoveTimeout"/>;
    /// then asks the engine. True only when inspect confirms it is not running (or the engine has no such container); a stop the
    /// engine refuses or does not answer is logged, and then the inspect decides.
    /// </summary>
    private async Task<bool> StopConfirmedAsync(string id, string key)
    {
        using (var bound = new CancellationTokenSource(RemoveTimeout, time))
        {
            try
            {
                await docker.Containers.StopContainerAsync(id, new ContainerStopParameters { WaitBeforeKillSeconds = StopWaitSeconds }, bound.Token);
            }
            catch (DockerContainerNotFoundException)
            {
                return true;
            }
            catch (Exception e)
            {
                log.LogWarning("Stopping the machine for {Workspace} failed: {ExceptionType}", key, e.GetType().Name);
            }
        }
        using var look = new CancellationTokenSource(RemoveTimeout, time);
        try
        {
            var inspect = await docker.Containers.InspectContainerAsync(id, look.Token);
            if (inspect.State is { Running: false, Paused: false, Restarting: false } && inspect.State.Status != "stopping") return true;
            log.LogWarning("The machine for {Workspace} is still running after its stop", key);
            return false;
        }
        catch (DockerContainerNotFoundException)
        {
            return true;
        }
        catch (Exception e)
        {
            log.LogWarning("Could not tell whether the machine for {Workspace} stopped: {ExceptionType}", key, e.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// Whether the engine's process list of the machine shows only its own init and forwarder (<see cref="IdleProcesses"/>).
    /// False when the list cannot be had or read within <see cref="RemoveTimeout"/>: a machine is never put to sleep under a
    /// process it could not see (the <see cref="SandboxSettings.AwakeHours"/> bound still does).
    /// </summary>
    private async Task<bool> OnlyItsOwnProcessesAsync(string id, string key, CancellationToken ct)
    {
        using var bound = new CancellationTokenSource(RemoveTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);
        try
        {
            var top = await docker.Containers.ListProcessesAsync(id, new ContainerListProcessesParameters(), linked.Token);
            var column = IdleProcesses.CommandColumn(top.Titles ?? []);
            if (column < 0) return false;
            return (top.Processes ?? []).All(p => p.Count > column && IdleProcesses.IsInfrastructure(p[column]));
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Could not list the processes of the machine for {Workspace}: {ExceptionType}", key, e.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// The writable layer's size of each named container, from the engine (<c>ListContainers</c> with sizes, about 80 ms for a
    /// 2 GB layer on Podman 5.7), filtered to those names so the engine sizes no other container. A name the engine does not
    /// list, or a list that fails within <see cref="RemoveTimeout"/>, is left out. Podman's name filter matches a part of a name,
    /// so the names are matched exactly here too.
    /// </summary>
    private async Task<Dictionary<string, long?>> LayerBytesAsync(IReadOnlyCollection<string> names)
    {
        var sizes = new Dictionary<string, long?>(StringComparer.Ordinal);
        if (names.Count == 0) return sizes;
        using var bound = new CancellationTokenSource(RemoveTimeout, time);
        try
        {
            var listed = await docker.Containers.ListContainersAsync(new ContainersListParameters
            {
                All = true,
                Size = true,
                Filters = new Dictionary<string, IDictionary<string, bool>>
                {
                    ["label"] = new Dictionary<string, bool> { [$"{SealFlags.OwnerLabel}={settings.Prefix}"] = true },
                    ["name"] = names.ToDictionary(n => n, _ => true, StringComparer.Ordinal),
                },
            }, bound.Token);
            foreach (var c in listed)
                foreach (var name in c.Names ?? [])
                    if (names.Contains(name.TrimStart('/'))) sizes[name.TrimStart('/')] = c.SizeRw;
        }
        catch (Exception e)
        {
            log.LogWarning("Could not measure the machines' layers: {ExceptionType}", e.GetType().Name);
        }
        return sizes;
    }

    /// <summary>
    /// What makes a kept machine unfit to start again: the seal's first difference (<see cref="SealFlags.Difference"/>), or an image
    /// id other than the one the configured image name names now (a rebuild or a retag). Null when it may be started.
    /// </summary>
    /// <remarks>
    /// The seal is held to what the container's OWN image says about its system paths (<see cref="SealFlags.SystemPathsLabel"/>; Podman
    /// lists an image's labels among its container's, which a row pins): that is what decides whether its writable root is safe, since
    /// a container keeps its own image's layers whatever the tag names now. The image id check then replaces a machine whose image is
    /// no longer the current one. So a pass that cannot read the image never removes a machine for a label it could not read.
    /// </remarks>
    private async Task<string?> KeptDifferenceAsync(ContainerInspectResponse inspect, string key, bool containers, CurrentImage image, CancellationToken ct)
    {
        var current = await image.GetAsync(ct);
        var systemPathsRoot = SealFlags.SystemPathsAreRoots(inspect.Config?.Labels);
        return seal.Difference(inspect, key, containers, systemPathsRoot) ?? (current is null ? null : SealFlags.ImageIdDifference(inspect, current.ID));
    }

    /// <summary>
    /// The configured image as the engine reports it now (its id, its <c>PATH</c>, its labels), asked once per decision or pass. Null
    /// (a pass's only) when the engine cannot say: a pass then removes no machine for its image (a command's own check, which asks
    /// again, still replaces one).
    /// </summary>
    private sealed class CurrentImage(Func<CancellationToken, Task<ImageInspectResponse?>> ask)
    {
        private Task<ImageInspectResponse?>? _image;

        public Task<ImageInspectResponse?> GetAsync(CancellationToken ct) => _image ??= ask(ct);

        /// <summary>For a command: the image, which <see cref="ImageOfThisCommand"/> never answers as null (a failure to ask throws).</summary>
        public async Task<ImageInspectResponse> RequiredAsync(CancellationToken ct) =>
            await GetAsync(ct) ?? throw new InvalidOperationException("The sandbox's runtime image could not be read.");
    }

    /// <summary>For a command: the image is asked of the engine now, and a failure to ask is the command's error.</summary>
    private CurrentImage ImageOfThisCommand() => new(async ct => await docker.Images.InspectImageAsync(settings.Image, ct));

    /// <summary>A new <see cref="CurrentImage"/> for one pass.</summary>
    private CurrentImage ImageOfThisPass() => new(async ct =>
    {
        try
        {
            return await docker.Images.InspectImageAsync(settings.Image, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Could not look at the image {Image}: {ExceptionType}", settings.Image, e.GetType().Name);
            return null;
        }
    });

    /// <summary>
    /// For the service's start only: the times of last use died with the previous process, so every container labelled as this
    /// prefix's is an orphan, but a kept machine (<see cref="Persists"/>) that matches the seal and the image, running or
    /// stopped, stays: one that runs is stopped (its socket's folder is gone with the start's sweep), and each is measured and
    /// counted as used now. Every other one, workspace or helper, running or not (a created-only one, one without its workspace
    /// label, one under an old seal or image), is removed. One that cannot be removed or stopped is logged and left (it does not
    /// stop the service starting); the next start tries again, and a workspace container among them is replaced at its next use
    /// (its key has no socket of this process's) or reaped. Their sockets need no closing: the start's sweep
    /// (<see cref="EgressSockets.StartAsync"/>) has deleted every key's folder.
    /// </summary>
    public async Task ReapOrphansAsync(CancellationToken ct)
    {
        var removed = 0;
        var image = ImageOfThisPass();
        var kept = new List<string>();
        foreach (var container in await OwnedAsync(ct))
        {
            var key = container.Labels.TryGetValue(SealFlags.WorkspaceLabel, out var label) && WorkspaceKey.IsValid(label) ? label : null;
            if (key is not null && await KeepAtStartAsync(container, key, image, ct))
            {
                kept.Add(key);
                continue;
            }
            if (await TryRemoveAsync(container.ID, key)) removed++;
        }
        if (removed > 0) log.LogInformation("Removed {Count} containers left by an earlier start", removed);
        if (kept.Count > 0)
        {
            var sizes = await LayerBytesAsync([.. kept.Select(k => SandboxNames.Container(settings.Prefix, k))]);
            foreach (var key in kept)
            {
                var w = For(key);
                lock (w)
                {
                    w.LastUse = time.GetUtcNow();
                    if (sizes.TryGetValue(SandboxNames.Container(settings.Prefix, key), out var layer)) w.LayerBytes = layer;
                }
            }
            log.LogInformation("Kept {Count} machines from an earlier start", kept.Count);
        }
        // No scratch run survives a restart: whatever it left, with a container or without one, goes.
        await SweepScratchVolumesAsync(ct, onlyStray: false);
    }

    /// <summary>
    /// Whether the start keeps this container: a kept key's workspace container, running or exited (not one only created), whose
    /// flags and image match. One that runs is stopped; when the stop is not confirmed it is still kept (its memory counted), and
    /// its next command replaces it, since this start made no socket for its key.
    /// </summary>
    private async Task<bool> KeepAtStartAsync(ContainerListResponse container, string key, CurrentImage image, CancellationToken ct)
    {
        if (!Persists(key) || !Label(container, SealFlags.RoleLabel, SealFlags.WorkspaceRole) || container.State is not ("running" or "exited")) return false;
        ContainerInspectResponse? inspect;
        try
        {
            inspect = await InspectAsync(container.ID, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Could not inspect the machine for {Workspace}: {ExceptionType}", key, e.GetType().Name);
            return false;
        }
        if (inspect is null || await KeptDifferenceAsync(inspect, key, FlagFor(key, inspect), image, ct) is not null) return false;
        if (inspect.State?.Running == true && !await StopConfirmedAsync(container.ID, key))
            _admission.Hold(key, inspect.HostConfig?.Memory ?? seal.MemoryBytes);
        return true;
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

    /// <summary>
    /// The flag for containers inside the key's machine, as the latest request with the header said it (<see cref="MachineHeader"/>): last
    /// writer wins. What the key's container is made with, held to, and (when asleep) removed for. A request without the header (only an
    /// older core sends one, and it cannot tick or untick) clears a stored <c>n=1</c>, so the key is held to what its container has
    /// (<see cref="FlagFor"/>) and such a request never replaces or removes a machine for containers. It never clears a stored
    /// <c>n=0</c>: that is an untick the core sent, and a request that says nothing between it and the next command must not bring the
    /// machine's containers back. Only a header changes a stored <c>n=0</c>.
    /// </summary>
    public void SetContainers(string workspace, bool? containers)
    {
        // Nothing to say about a key that has no entry: no entry is made for it.
        var w = containers is null ? _workspaces.GetValueOrDefault(workspace) : For(workspace);
        if (w is null) return;
        lock (w)
        {
            if (containers is null && w.Containers == false) return;
            w.Containers = containers;
        }
    }

    /// <summary>
    /// The flag for the key, read once per decision (the caller passes it on to whatever it then makes): the latest stored one (<see cref="SetContainers"/>), else
    /// the existing container's own label (<see cref="SealFlags.ContainersOf"/>: no label reads as <c>n=0</c>), else <c>n=0</c>. An
    /// existing container whose label is present but unreadable reads as <c>n=0</c> too, which it does not have, so it differs.
    /// </summary>
    private bool FlagFor(string workspace, ContainerInspectResponse? existing)
    {
        var w = For(workspace);
        lock (w) return w.Containers ?? (existing is null ? false : SealFlags.ContainersOf(existing)) ?? false;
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
    /// that is stopped, differs from the seal (<see cref="SealFlags.Difference"/>), has a network socket folder this process
    /// has made no socket in or, with nothing in flight, uses more than half its pids. With commands in flight a running
    /// container that differs from the seal is not replaced (that would end them) and no new command is started in it.
    /// <para>
    /// A kept machine (<see cref="Persists"/>) is not replaced for being stopped: one that matches the seal and the image is
    /// woken (<see cref="WakeAsync"/>). It differs also when its image id is not the one the configured name names now. One that
    /// runs and is out of process ids (fewer than <see cref="PidsHeadroom"/> left between commands) is stopped and woken,
    /// keeping its layer. Any other difference replaces it, as for every key.
    /// </para>
    /// <para>
    /// The socket check is what makes the start's sweep safe: the sweep deletes every key's whole folder, and a container
    /// that outlived the start (its removal or stop failed) still binds the folder that was deleted, so it could never
    /// reach a socket again. Such a running container is replaced, never reused; a kept machine stopped at the start binds
    /// its folder again when it is started, after its socket is made.
    /// </para>
    /// </summary>
    private async Task<string> EnsureLockedAsync(string workspace, bool busy, CancellationToken ct)
    {
        var name = SandboxNames.Container(settings.Prefix, workspace);
        var kept = Persists(workspace);

        var existing = await InspectAsync(name, ct);
        // Read once, here: what is compared and what is then made (or started, or replaced) is the same flag, whoever calls SetContainers meanwhile.
        var containers = FlagFor(workspace, existing);
        // And the image, asked at most once: a kept machine's image id is compared with it, and a new container is made from it (its
        // id, PATH and labels). A running container is held to its own image's label (KeptDifferenceAsync).
        var image = ImageOfThisCommand();
        if (existing is not null)
        {
            var running = existing.State?.Running == true;
            var difference = kept
                ? await KeptDifferenceAsync(existing, workspace, containers, image, ct)
                : !running ? "not running"
                : seal.Difference(existing, workspace, containers, SealFlags.SystemPathsAreRoots(existing.Config?.Labels));
            if (difference is null && running && SealFlags.HasNetworkSocket(workspace) && !egress.IsListening(workspace)) difference = "no network socket of this start";
            if (difference is not null && running && busy)
            {
                log.LogWarning("The container for {Workspace} differs from the seal ({Difference}) while commands run in it; starting nothing in it", workspace, difference);
                throw new InvalidOperationException("The workspace's container differs from the seal; it is replaced once its commands have ended.");
            }
            if (difference is null && kept)
            {
                if (!running) return await WakeAsync(workspace, existing.ID, containers, image, ct);
                // With a command in flight, its processes count: a busy machine is not a fork bomb's leftovers.
                if (busy || !await OutOfProcessIdsAsync(existing.ID, settings.PidsLimit - PidsHeadroom, ct)) return existing.ID;
                log.LogWarning("Restarting the machine for {Workspace}: out of process ids", workspace);
                if (!await StopConfirmedAsync(existing.ID, workspace)) throw new InvalidOperationException(RestartFailed);
                _admission.Release(workspace);
                return await WakeAsync(workspace, existing.ID, containers, image, ct);
            }
            // With a command in flight, its processes count: a busy container is not a fork bomb's leftovers.
            if (difference is null && !busy && await OutOfProcessIdsAsync(existing.ID, settings.PidsLimit / 2, ct)) difference = "out of process ids";
            if (difference is null) return existing.ID;
            log.LogWarning("Replacing the container for {Workspace}: {Difference}", workspace, difference);
            if (await RemoveAsync(existing.ID)) Gone(workspace, For(workspace));
        }
        return await CreateAsync(workspace, containers, image, ct);
    }

    /// <summary>
    /// Makes and starts the key's container, under its lock: its memory reserved first (<see cref="MachineAdmission.Reserve"/>,
    /// which refuses before anything is made), its volume, its socket, then the container, from the image <paramref name="image"/>
    /// says (one that the engine then reports made from another image id, retagged in between, is removed and the command fails:
    /// its flags followed the labels of the image it was asked about). Started, a person's own is given its two folders
    /// (<see cref="GrantAgentDirsAsync"/>) before any command can run. A failure releases the memory and removes what was made.
    /// </summary>
    private async Task<string> CreateAsync(string workspace, bool containers, CurrentImage image, CancellationToken ct)
    {
        _admission.Reserve(workspace, seal.MemoryBytes);
        try
        {
            var current = await image.RequiredAsync(ct);
            var systemPathsRoot = SealFlags.SystemPathsAreRoots(current.Config?.Labels);
            await EnsureVolumeAsync(SandboxNames.WorkspaceVolume(settings.Prefix, workspace), workspace, ct);
            // The socket first: the container binds its folder, which must be the one the service listens in.
            if (SealFlags.HasNetworkSocket(workspace)) await egress.EnsureAsync(workspace, ct);
            var created = await seal.Profile.CreateContainerAsync(docker, seal.For(workspace, PathOf(current), containers, systemPathsRoot), ct);
            try
            {
                if (await InspectAsync(created.ID, ct) is not { } made || SealFlags.ImageIdDifference(made, current.ID) is not null)
                {
                    log.LogWarning("The container for {Workspace} was made from another image than the one asked about; removing it", workspace);
                    throw new InvalidOperationException(ImageChanged);
                }
                await docker.Containers.StartContainerAsync(created.ID, new ContainerStartParameters(), ct);
                await delays.AfterContainerStartAsync();
            }
            catch
            {
                await RemoveAsync(created.ID);
                throw;
            }
            // Never throws (its own bound, every failure logged), so nothing after the start can leave a running container whose
            // memory is released: a command given up on during it still leaves the machine reserved and its folders given.
            await GrantAgentDirsAsync(workspace, created.ID, containers, systemPathsRoot);
            log.LogInformation("Started the container for {Workspace}", workspace);
            return created.ID;
        }
        catch
        {
            _admission.Release(workspace);
            throw;
        }
    }

    /// <summary>
    /// Starts a kept machine that matches, under the key's lock: its memory reserved, a socket of this start made (the machine
    /// binds its folder when it starts), then the start. A machine that cannot start (the start throws, or it is not running
    /// once it has) is replaced once (<see cref="ReplaceAsync"/>); a failure of the replacement is the error. A socket that
    /// cannot be made is the command's error, and the machine is left as it is.
    /// </summary>
    private async Task<string> WakeAsync(string workspace, string id, bool containers, CurrentImage image, CancellationToken ct)
    {
        _admission.Reserve(workspace, seal.MemoryBytes);
        // Before the try: a socket that cannot be made (a full disk, the folder's permissions) is not a machine that cannot
        // boot, and must not cost the person what is installed in it. The command fails with it.
        try
        {
            if (SealFlags.HasNetworkSocket(workspace)) await egress.EnsureAsync(workspace, ct);
        }
        catch
        {
            _admission.Release(workspace);
            throw;
        }
        // Its image id is the current one (it matched), so the current image's label is its own. Read before the start, so nothing
        // that reads it can be taken for a machine that cannot start.
        var systemPathsRoot = SealFlags.SystemPathsAreRoots((await image.RequiredAsync(ct)).Config?.Labels);
        try
        {
            await docker.Containers.StartContainerAsync(id, new ContainerStartParameters(), ct);
            if (await InspectAsync(id, ct) is { State.Running: true })
            {
                await GrantAgentDirsAsync(workspace, id, containers, systemPathsRoot);
                log.LogInformation("Woke the machine for {Workspace}", workspace);
                return id;
            }
            log.LogWarning("The machine for {Workspace} stopped as it started; replacing it", workspace);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("The machine for {Workspace} could not start ({ExceptionType}); replacing it", workspace, e.GetType().Name);
        }
        return await ReplaceAsync(workspace, id, containers, image, ct);
    }

    /// <summary>Removes a kept machine that cannot run and makes a new one, under the key's lock. The workspace's files stay; its layer goes.</summary>
    private async Task<string> ReplaceAsync(string workspace, string id, bool containers, CurrentImage image, CancellationToken ct)
    {
        if (!await RemoveAsync(id)) throw new InvalidOperationException(PreemptFailed);
        Gone(workspace, For(workspace));
        return await CreateAsync(workspace, containers, image, ct);
    }

    /// <summary>
    /// Gives a person's own agent the two folders <c>pip install</c> writes as typed (<see cref="SealFlags.AgentDirsCommand"/>, run as
    /// container root by its absolute path), right after its container starts (made or woken), under the key's lock, so no command
    /// runs before it. Only for a person's own workspace (by its profile, never by the container's user: a room may be made as root
    /// too) and only on an image whose system paths are root's (an older image gave them to the agent already). A failure is logged
    /// and the start goes on: nothing about the workspace's walls depends on it; without it the agent's own installs are refused.
    /// </summary>
    /// <remarks>
    /// It is bounded by its own <see cref="RemoveTimeout"/>, never by the command's token, as a removal or a stop is: it must happen
    /// whether or not the command that started the machine is still wanted. It holds the key's lock, and in a person's own workspace
    /// the agent (who has sudo) can make the script hang, so the whole exec is awaited as <c>WaitAsync(bound)</c>, as the killer and
    /// the memory read are: an engine call that does not honour its token cannot hold the lock past the bound. It never throws.
    /// </remarks>
    /// <returns>True when the folders were given or there were none to give; false when the grant failed (logged). The callers go on either way.</returns>
    private async Task<bool> GrantAgentDirsAsync(string workspace, string id, bool containers, bool systemPathsRoot)
    {
        if (!systemPathsRoot || !SealFlags.IsPrivate(SealFlags.ProfileOf(workspace, containers))) return true;
        using var bound = new CancellationTokenSource(RemoveTimeout, time);
        try
        {
            var exit = await GrantExitCodeAsync(id, bound.Token).WaitAsync(bound.Token);
            if (exit == 0) return true;
            if (exit is null) log.LogWarning("The agent's pip folders were not seen given in {Workspace}", workspace);
            else log.LogWarning("The agent's pip folders could not be given in {Workspace} (exit {ExitCode}); its installs there are refused", workspace, exit);
        }
        catch (Exception e)
        {
            log.LogWarning("The agent's pip folders could not be given in {Workspace}: {ExceptionType}", workspace, e.GetType().Name);
        }
        return false;
    }

    /// <summary>The grant's exec, run to its end: its exit code, or null when the engine still calls it running after a second.</summary>
    private async Task<long?> GrantExitCodeAsync(string id, CancellationToken bound)
    {
        var exec = await docker.Exec.CreateContainerExecAsync(id, new ContainerExecCreateParameters
        {
            AttachStdout = true,
            AttachStderr = true,
            User = SealFlags.PrivateContainerUser,
            TTY = false,
            Cmd = [SealFlags.AgentDirsCommand],
        }, bound);
        using (var stream = await docker.Exec.StartContainerExecAsync(exec.ID, new ContainerExecStartParameters(), bound))
            await stream.ReadOutputToEndAsync(bound);
        // The engine records the exit code just after the stream ends.
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var ended = await docker.Exec.InspectContainerExecAsync(exec.ID, bound);
            if (!ended.Running) return ended.ExitCode;
            await Task.Delay(TimeSpan.FromMilliseconds(25), bound);
        }
        return null;
    }

    /// <summary>
    /// For a command whose exec could not be made in the kept machine <paramref name="id"/> because it is not running (it stopped
    /// as it woke, its command unable to start, or since): under the key's lock, replaces it once and returns the new id; or the
    /// id of the running machine another command already put in its place. Null when there is nothing to do here: not a kept
    /// key, the machine is gone (a delete) or running, or an exclusive or preempt is holding the key (a restore must not run
    /// beside a new container); the caller's error then stands.
    /// </summary>
    public async Task<string?> HealAsync(string workspace, string id, CancellationToken ct)
    {
        if (!Persists(workspace)) return null;
        var w = For(workspace);
        await w.Container.WaitAsync(ct);
        try
        {
            lock (w)
                if (w.HoldingOut > 0) return null;
            var existing = await InspectAsync(SandboxNames.Container(settings.Prefix, workspace), ct);
            if (existing is null) return null;
            if (existing.State?.Running == true) return existing.ID == id ? null : existing.ID;
            if (existing.ID != id) return null;
            log.LogWarning("The machine for {Workspace} is not running under a command; replacing it", workspace);
            return await ReplaceAsync(workspace, id, FlagFor(workspace, existing), ImageOfThisCommand(), ct);
        }
        finally
        {
            w.Container.Release();
        }
    }

    /// <summary>The key's container is gone: its memory is released and its layer's size forgotten.</summary>
    private void Gone(string workspace, Workspace w)
    {
        _admission.Release(workspace);
        lock (w) w.LayerBytes = null;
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
        /// <summary>A kept machine's writable layer, in bytes, as measured when it last went to sleep or at the service's start; null when unknown or gone.</summary>
        public long? LayerBytes;
        /// <summary>The flag for containers inside the machine from the latest request that carried one; null when the latest carried none.</summary>
        public bool? Containers;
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
    /// ready, so the workspace is not quiet). A kept machine (<see cref="Persists"/>) is stopped instead, once inspect confirms
    /// it, which keeps its layer.
    /// </summary>
    /// <returns>True when the container was removed (or the kept machine stopped).</returns>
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
            if (Persists(workspace))
            {
                // A kept machine is stopped, which ends the command as surely, and keeps what is installed in it (an undo, too,
                // promises that). It starts again at the next command.
                if (!await StopConfirmedAsync(id, workspace)) return false;
                _admission.Release(workspace);
                return true;
            }
            if (!await RemoveAsync(id)) return false;
            Gone(workspace, w);
            return true;
        }
        finally
        {
            w.Container.Release();
        }
    }

    /// <summary>
    /// True when more than <paramref name="over"/> pids are in use between commands: what a fork bomb leaves behind, since its
    /// first shell returns at once and the bomb outlives its command, hovering just under the limit (it never falls far:
    /// each process that ends is replaced). Such a container is replaced (a kept machine: restarted), not reused; its files
    /// stay in the volume. The bound is half the limit for a container that is not kept, and the limit less
    /// <see cref="PidsHeadroom"/> for a kept machine, where a server's threads may stay between commands.
    /// </summary>
    private async Task<bool> OutOfProcessIdsAsync(string id, long over, CancellationToken ct)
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
        return stats.Value?.PidsStats?.Current is { } current && (long)current > over;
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
    private static string PathOf(ImageInspectResponse image) =>
        image.Config?.Env?.FirstOrDefault(e => e.StartsWith("PATH=", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("The sandbox image sets no PATH.");
}
