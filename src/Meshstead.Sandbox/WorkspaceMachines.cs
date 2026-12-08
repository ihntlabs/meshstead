using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// One machine per workspace key, whatever the backend (<see cref="IMachineBackend"/>) makes it of. No code path takes a machine id
/// from anywhere but the key's own look under its lock (<see cref="UseAsync"/>, and <see cref="EnsureAsync"/> through it).
/// <para>
/// The key's network socket (<see cref="EgressSockets"/>) is made before its machine is created or started, and closed only
/// once the machine is confirmed gone, or (a kept machine, <see cref="Persists"/>) confirmed stopped, and no new one can be
/// made or started meanwhile: by an idle reap or sleep (under the key's lock) or a workspace's delete (under its preempt's
/// hold). A running machine this process did not make the socket for is never used: it is replaced (see
/// <see cref="EnsureLockedAsync"/>).
/// </para>
/// <para>
/// Per workspace key it keeps a lock (held while the machine is looked at, made, replaced or removed), the number of
/// commands in flight, how many exclusives and preempts are holding new commands out, and the time of last use. A
/// command is counted in flight before the lock is let go, so a reap or a replacement can never land between "ensured"
/// and "running"; and a machine with a command in flight is never replaced or reaped, except by
/// <see cref="PreemptAsync"/>.
/// </para>
/// </summary>
sealed class WorkspaceMachines(IMachineBackend backend, SandboxSettings settings, EgressSockets egress, IRunnerDelays delays,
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

    /// <summary>A kept machine is restarted between commands only when fewer than this many process ids are left: a fork bomb's leftovers, not a server's threads.</summary>
    private const int PidsHeadroom = 64;
    private const long MiB = 1024 * 1024;

    /// <summary>One entry per workspace key used since the service started (a few fields each; never removed, so a key always has one lock), except a scratch key's, which <see cref="ForgetScratch"/> drops once its workspace is gone.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Workspace> _workspaces = new(StringComparer.Ordinal);

    private readonly MachineAdmission _admission = new(settings);

    /// <summary>How many workspace keys have an entry (tests look at it).</summary>
    internal int TrackedWorkspaces => _workspaces.Count;

    /// <summary>The memory sum check of running machines (<see cref="SandboxSettings.TotalMemoryMb"/>).</summary>
    internal MachineAdmission Admission => _admission;

    /// <summary>
    /// Whether the key's machine is a kept machine (<see cref="SandboxSettings.KeepStopped"/>, a person's own workspace or a room's, never a
    /// scratch one): idle, it
    /// is stopped, not removed, and its next command starts it again with its writable layer; a restart of the service stops it
    /// and keeps it; a restore stops it. It is still replaced when its flags or its image differ, and removed when its workspace
    /// is deleted.
    /// </summary>
    public bool Persists(string key) => settings.KeepStopped && MachineProfile.KindOf(key) != MachineKind.Scratch;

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
    /// Under the key's lock, makes sure the machine is there and counts this command in flight; then, outside the
    /// lock, runs it. Commands in one workspace run side by side in its one machine. Waiting for the lock or for an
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

    /// <summary>The id of the workspace's running machine, creating and starting it when there is none. A use with no command.</summary>
    public Task<string> EnsureAsync(string workspace, CancellationToken ct) => UseAsync(workspace, id => Task.FromResult(id), ct);

    /// <summary>
    /// Checks whether <paramref name="workspace"/> currently has a running machine capable of TCP tunnelling, without booting a
    /// stopped machine. When running, updates its last-use timestamp so <see cref="IdleReaper"/> keeps it warm while active preview
    /// traffic flows without holding <c>InFlight</c> across long-lived tunnels.
    /// </summary>
    public bool TryTouchRunning(string workspace, out string id)
    {
        if (backend is ITcpTunnelBackend tcp && tcp.TryGetRunningId(workspace, out id))
        {
            var w = For(workspace);
            lock (w) w.LastUse = time.GetUtcNow();
            return true;
        }
        id = "";
        return false;
    }

    /// <summary>
    /// Checks whether <paramref name="workspace"/> currently has a running machine capable of TCP tunnelling, without booting a
    /// stopped machine and without updating its last-use timestamp (used for passive port inspection so polling never prevents idle sleep).
    /// </summary>
    public bool TryGetRunning(string workspace, out string id)
    {
        if (backend is ITcpTunnelBackend tcp && tcp.TryGetRunningId(workspace, out id))
            return true;
        id = "";
        return false;
    }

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
    /// machine, which ends them (their calls answer as failed or timed out), then runs <paramref name="work"/> with
    /// no machine there. Commands held out start, in a new machine, when it returns. When the machine cannot be
    /// confirmed gone (the backend does not answer the removal, or refuses it), <paramref name="work"/> is not run and
    /// this throws. With <paramref name="wait"/> (a delete's, not a restore's), the commands already in flight are first
    /// given up to that long to end by themselves (new ones are held out meanwhile, as for an exclusive), and the machine
    /// is removed once they have, or the wait is out.
    /// <para>
    /// <paramref name="keepMachine"/> (a restore's): a kept machine (<see cref="Persists"/>) is stopped instead, which ends what
    /// runs in it just as surely, and <paramref name="work"/> runs only once the backend confirms it is not running; it starts again,
    /// with its writable layer, at the next command. All a restore needs is that nothing can write the workspace. A key that is
    /// not kept is removed either way. <paramref name="flush"/> (a stop's): the files stay, so they are written out before the removal
    /// (<see cref="IMachineBackend.FlushAsync"/>).
    /// </para>
    /// </summary>
    public async Task<T> PreemptAsync<T>(string workspace, Func<Task<T>> work, CancellationToken ct, TimeSpan wait = default, bool keepMachine = false, bool flush = false)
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
                    if (await backend.LookAsync(workspace, ct) is { } existing)
                    {
                        // The work (a restore) must never run while the old machine could still write the workspace.
                        if (keepMachine && Persists(workspace))
                        {
                            log.LogInformation("Stopping the machine for {Workspace}, ending what runs in it", workspace);
                            if (!await backend.StopConfirmedAsync(existing.Id, workspace)) throw new InvalidOperationException(PreemptStopFailed);
                            _admission.Release(workspace);
                        }
                        else
                        {
                            log.LogInformation("Removing the container for {Workspace}, ending what runs in it", workspace);
                            if (flush) await backend.FlushAsync(existing.Id, workspace);
                            if (!await backend.RemoveAsync(existing.Id, workspace)) throw new InvalidOperationException(PreemptFailed);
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
    /// Every workspace machine of this service with no command in flight, nothing holding it, and a last use older than
    /// <see cref="SandboxSettings.IdleSeconds"/> is, if it is a kept machine (<see cref="Persists"/>), put to sleep
    /// (<see cref="SleepAsync"/>) when it runs only its own infrastructure (<see cref="IMachineBackend.OnlyInfrastructureAsync"/>) or
    /// its last use is older than <see cref="SandboxSettings.AwakeHours"/>, and removed when it is asleep under an old seal or image;
    /// any other is stopped and removed. Returns how many went to sleep or were removed. Never touches anything that is not a key's
    /// machine (a helper, which may be mid-snapshot). Workspaces stay.
    /// </summary>
    public async Task<int> ReapIdleAsync(CancellationToken ct)
    {
        var idle = TimeSpan.FromSeconds(settings.IdleSeconds);
        var awake = TimeSpan.FromHours(settings.AwakeHours);
        var reaped = 0;
        var decision = backend.Begin(pass: true);
        var owned = await backend.ListAsync(ct);
        foreach (var machine in owned)
        {
            if (!machine.IsMachine) continue;
            if (machine.Key is not { } key) continue;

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
                    if (await IdleMachineAsync(machine, key, w, unused > awake, decision, ct)) reaped++;
                    continue;
                }
                if (await TryRemoveAsync(machine.Id, key))
                {
                    reaped++;
                    Gone(key, w);
                    // Gone, and the key's lock is held: no new machine binds the folder while it goes. The lock keeps this tidy;
                    // what keeps it safe is the use-time check in EnsureLockedAsync: a machine made beside a closed socket (were the
                    // close ever outside the lock) answers 503 and is replaced at its next command, since its key has no socket.
                    await CloseSocketAsync(key);
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                // One machine the backend fails on (Podman answers 500 for one in the middle of its removal) is left for the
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
        await CloseRefusedSocketsAsync(ct);
        // A scratch workspace is meant to be gone with its run. When the run never came, its machine has just gone idle; its
        // files (and those of any scratch key left without a machine) go in this pass too.
        await SweepScratchAsync(ct, onlyStray: true);
        return reaped;
    }

    /// <summary>
    /// Releases the memory of every key the admission holds whose machine is not running, as the backend says now: one whose
    /// removal timed out and that the backend finished later, one removed or stopped behind the service's back. Releases are
    /// otherwise made only by the paths that see a machine go, so without this such a key would hold its memory until the
    /// service restarts. Each key is looked at under its lock, and only with nothing in flight and nothing holding it; one
    /// listed as running is left, and one the backend cannot be asked about is left for the next pass.
    /// </summary>
    private async Task ReconcileAdmissionAsync(IReadOnlyList<MachineLook> owned, CancellationToken ct)
    {
        var running = owned.Where(m => m.State == MachineState.Running && m.IsMachine && m.Key is not null)
            .Select(m => m.Key!).ToHashSet(StringComparer.Ordinal);
        foreach (var key in _admission.Keys())
        {
            if (running.Contains(key) || !WorkspaceKey.IsValid(key)) continue;
            var w = For(key);
            if (!await w.Container.WaitAsync(TimeSpan.Zero, ct)) continue;
            try
            {
                bool busy;
                lock (w) busy = w.InFlight > 0 || w.HoldingOut > 0;
                if (busy || await backend.LookAsync(key, ct) is { State: MachineState.Running }) continue;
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
    /// Closes the socket of every key the backend refuses (<see cref="IMachineBackend.Refuses"/>) whose machine is confirmed not running:
    /// the ones the start and make paths could not see, a machine quarantined under a command (its record and layer are discarded, so
    /// the pass never lists it again). Each key is looked at under its lock; one whose machine runs on (a stuck VMM) is left for the
    /// next pass. A refused key has no machine to run a command: its commands in flight are being refused or ended.
    /// </summary>
    private async Task CloseRefusedSocketsAsync(CancellationToken ct)
    {
        foreach (var key in egress.ListeningKeys())
        {
            if (!backend.Refuses(key)) continue;
            var w = For(key);
            if (!await w.Container.WaitAsync(TimeSpan.Zero, ct)) continue;
            try
            {
                if (await RunsOnAsync(key)) continue;
                await CloseSocketAsync(key);
                log.LogWarning("Closed the network socket of {Workspace}, whose machine is refused", key);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("Could not close the network socket of {Workspace}: {ExceptionType}", key, e.GetType().Name);
            }
            finally
            {
                w.Container.Release();
            }
        }
    }

    /// <summary>
    /// The idle pass for one kept machine that is due, under its key's lock. Asleep already (stopped, or never started, as the
    /// backend says now, not the list read before the lock): removed when it differs from what is wanted or from the image (it would
    /// never be started again), and otherwise left; nothing it holds is reserved. Running: put to sleep when it runs only its own
    /// processes, or when <paramref name="pastAwake"/>.
    /// </summary>
    /// <returns>True when it went to sleep, or was removed.</returns>
    private async Task<bool> IdleMachineAsync(MachineLook machine, string key, Workspace w, bool pastAwake, IDecision decision, CancellationToken ct)
    {
        if (machine.State != MachineState.Running)
        {
            // The list was read before this key's lock: decide on what the backend says now.
            if (await backend.LookAgainAsync(machine, ct) is not { } asleep) return false;
            if (asleep.State == MachineState.Running) return pastAwake || await OnlyItsOwnProcessesAsync(machine.Id, key, ct) ? await SleepAsync(machine.Id, key, w) : false;
            _admission.Release(key);
            if (await backend.DifferenceAsync(asleep, Want(key, FlagFor(key, asleep)), decision, ct) is not { } difference) return false;
            log.LogInformation("Removing the sleeping machine for {Workspace}: {Difference}", key, difference);
            if (!await TryRemoveAsync(machine.Id, key)) return false;
            Gone(key, w);
            await CloseSocketAsync(key);
            return true;
        }
        if (!pastAwake && !await OnlyItsOwnProcessesAsync(machine.Id, key, ct)) return false;
        return await SleepAsync(machine.Id, key, w);
    }

    /// <summary>
    /// Puts a kept machine to sleep: stops it (<see cref="IMachineBackend.StopConfirmedAsync"/>) and, only when the backend confirms it
    /// is not running, closes its network socket, releases its memory and measures its writable layer (<see cref="Workspace.LayerBytes"/>).
    /// A stop that is not confirmed leaves all three; the next pass tries again. Under the key's lock.
    /// </summary>
    private async Task<bool> SleepAsync(string id, string key, Workspace w)
    {
        if (!await backend.StopConfirmedAsync(id, key)) return false;
        // Stopped, and the key's lock is held: nothing binds the folder until the next start, which makes the socket again first.
        await CloseSocketAsync(key);
        _admission.Release(key);
        // A measurement that fails keeps the last good one: the warning must not vanish when the engine is busiest.
        if ((await backend.DiskBytesAsync([key])).TryGetValue(key, out var layer)) lock (w) w.LayerBytes = layer;
        log.LogInformation("The machine for {Workspace} went to sleep", key);
        return true;
    }

    /// <summary>
    /// Whether the machine runs only its own infrastructure (<see cref="IMachineBackend.OnlyInfrastructureAsync"/>). False when the
    /// backend cannot say (logged): a machine is never put to sleep under a process it could not see (the
    /// <see cref="SandboxSettings.AwakeHours"/> bound still does).
    /// </summary>
    private async Task<bool> OnlyItsOwnProcessesAsync(string id, string key, CancellationToken ct)
    {
        try
        {
            return await backend.OnlyInfrastructureAsync(id, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Could not list the processes of the machine for {Workspace}: {ExceptionType}", key, e.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// For the service's start only: the times of last use died with the previous process, so every machine of this service's is
    /// an orphan, but a kept machine (<see cref="Persists"/>) that matches, running or stopped, stays: one that runs is stopped (its
    /// socket's folder is gone with the start's sweep), and each is measured and counted as used now. Every other one, machine or
    /// helper, running or not (a created-only one, one without its workspace label, one under an old seal or image), is removed. One
    /// that cannot be removed or stopped is logged and left (it does not stop the service starting); the next start tries again, and
    /// a workspace machine among them is replaced at its next use (its key has no socket of this process's) or reaped. Their sockets
    /// need no closing: the start's sweep (<see cref="EgressSockets.StartAsync"/>) has deleted every key's folder.
    /// </summary>
    public async Task ReapOrphansAsync(CancellationToken ct)
    {
        var removed = 0;
        var decision = backend.Begin(pass: true);
        var kept = new List<string>();
        foreach (var machine in await backend.ListAsync(ct))
        {
            var key = machine.Key;
            if (key is not null && await KeepAtStartAsync(machine, key, decision, ct))
            {
                kept.Add(key);
                continue;
            }
            if (await TryRemoveAsync(machine.Id, key)) removed++;
        }
        if (removed > 0) log.LogInformation("Removed {Count} containers left by an earlier start", removed);
        if (kept.Count > 0)
        {
            var sizes = await backend.DiskBytesAsync(kept);
            foreach (var key in kept)
            {
                var w = For(key);
                lock (w)
                {
                    w.LastUse = time.GetUtcNow();
                    if (sizes.TryGetValue(key, out var layer)) w.LayerBytes = layer;
                }
            }
            log.LogInformation("Kept {Count} machines from an earlier start", kept.Count);
        }
        // No scratch run survives a restart: whatever it left, with a machine or without one, goes.
        await SweepScratchAsync(ct, onlyStray: false);
    }

    /// <summary>
    /// Whether the start keeps this machine: a kept key's workspace machine, running or stopped (not one only created), that matches.
    /// One that runs is stopped; when the stop is not confirmed it is still kept (its memory counted), and its next command replaces
    /// it, since this start made no socket for its key.
    /// </summary>
    private async Task<bool> KeepAtStartAsync(MachineLook machine, string key, IDecision decision, CancellationToken ct)
    {
        if (!Persists(key) || !machine.IsMachine || machine.State is not (MachineState.Running or MachineState.Stopped)) return false;
        MachineLook? now;
        try
        {
            now = await backend.LookAgainAsync(machine, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Could not inspect the machine for {Workspace}: {ExceptionType}", key, e.GetType().Name);
            return false;
        }
        if (now is null || await backend.DifferenceAsync(now, Want(key, FlagFor(key, now)), decision, ct) is not null) return false;
        if (now.State == MachineState.Running && !await backend.StopConfirmedAsync(machine.Id, key))
            _admission.Hold(key, now.ReservedBytes);
        return true;
    }

    /// <summary>The bound of removing one scratch workspace.</summary>
    private static readonly TimeSpan ScratchVolumeTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Removes the workspaces of this service's that belong to a scratch key. <paramref name="onlyStray"/>: only those whose key has
    /// no machine, nothing in flight and no one holding the key's lock (the idle reaper's pass; a workspace with a machine is its
    /// machine's business). Otherwise every one (the start-up pass, when no key can be in use). A pass that fails is logged and does
    /// not stop the caller: the next one tries again.
    /// </summary>
    private async Task SweepScratchAsync(CancellationToken ct, bool onlyStray)
    {
        var removed = 0;
        try
        {
            foreach (var key in (await backend.Workspaces.KeysAsync(ct)).Where(WorkspaceKey.IsScratch))
            {
                if (!onlyStray)
                {
                    if (await TryRemoveScratchAsync(key)) removed++;
                    continue;
                }
                var w = For(key);
                if (!await w.Container.WaitAsync(TimeSpan.Zero, ct)) continue;
                var swept = false;
                try
                {
                    bool busy;
                    lock (w) busy = w.InFlight > 0 || w.HoldingOut > 0;
                    if (busy || await backend.LookAsync(key, ct) is not null) continue;
                    swept = await TryRemoveScratchAsync(key);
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

    /// <summary>
    /// Removes a scratch key's workspace, within <see cref="ScratchVolumeTimeout"/>. True when it is gone; a failure is logged (the
    /// key and the exception type) and left for the next pass.
    /// </summary>
    private async Task<bool> TryRemoveScratchAsync(string key)
    {
        try
        {
            using var bound = new CancellationTokenSource(ScratchVolumeTimeout, time);
            await backend.Workspaces.DeleteAsync(key, bound.Token);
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
    /// One machine of a reap pass: true only when it is confirmed gone. A removal the backend refuses or does not
    /// answer is logged (the workspace key and the exception type) and left for the next pass; it never stops the pass.
    /// </summary>
    private async Task<bool> TryRemoveAsync(string id, string? workspace)
    {
        try
        {
            if (await backend.RemoveAsync(id, workspace)) return true;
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
    /// writer wins. What the key's machine is made with, held to, and (when asleep) removed for. A request without the header (only an
    /// older core sends one, and it cannot tick or untick) clears a stored <c>n=1</c>, so the key is held to what its machine has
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
    /// the existing machine's own (<see cref="MachineLook.Containers"/>: for containers, no label reads as <c>n=0</c>), else <c>n=0</c>. An
    /// existing machine whose flag is present but unreadable reads as <c>n=0</c> too, which it does not have, so it differs.
    /// </summary>
    private bool FlagFor(string workspace, MachineLook? existing)
    {
        var w = For(workspace);
        lock (w) return w.Containers ?? (existing is null ? false : existing.Containers) ?? false;
    }

    /// <summary>What the key's machine is to be for this decision: its kind, the flag read once (<see cref="FlagFor"/>), and whether it is kept.</summary>
    private MachineWant Want(string key, bool containers) => new(key, MachineProfile.KindOf(key), containers, Persists(key));

    private Workspace For(string workspace)
    {
        if (!WorkspaceKey.IsValid(workspace)) throw new ArgumentException("That is not a workspace key.", nameof(workspace));
        return _workspaces.GetOrAdd(workspace, _ => new Workspace());
    }

    /// <summary>Waits out any hold, then, under the key's lock, ensures the machine and counts one more command in flight.</summary>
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
                // work now: making a machine on the workspace then would run beside a restore. Wait for it instead.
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
    /// Under the key's lock: the id of the workspace's running machine, making it when there is none and replacing one
    /// that is stopped, differs from what is wanted (<see cref="IMachineBackend.DifferenceAsync"/>), has a network socket folder this
    /// process has made no socket in or, with nothing in flight, uses more than half its pids. With commands in flight a running
    /// machine that differs is not replaced (that would end them) and no new command is started in it.
    /// <para>
    /// A kept machine (<see cref="Persists"/>) is not replaced for being stopped: one that matches, its image included, is woken
    /// (<see cref="WakeAsync"/>). One that runs and is out of process ids (fewer than <see cref="PidsHeadroom"/> left between
    /// commands) is stopped and woken, keeping its layer. Any other difference replaces it, as for every key.
    /// </para>
    /// <para>
    /// The socket check is what makes the start's sweep safe: the sweep deletes every key's whole folder, and a machine
    /// that outlived the start (its removal or stop failed) still binds the folder that was deleted, so it could never
    /// reach a socket again. Such a running machine is replaced, never reused; a kept machine stopped at the start binds
    /// its folder again when it is started, after its socket is made.
    /// </para>
    /// </summary>
    private async Task<string> EnsureLockedAsync(string workspace, bool busy, CancellationToken ct)
    {
        var kept = Persists(workspace);

        var existing = await backend.LookAsync(workspace, ct);
        // Read once, here: what is compared and what is then made (or started, or replaced) is the same flag, whoever calls SetContainers meanwhile.
        var want = Want(workspace, FlagFor(workspace, existing));
        // And the decision, which asks the backend at most once for what it compares against (for containers, the image: a kept
        // machine's image id is compared with it, and a new container is made from it).
        var decision = backend.Begin(pass: false);
        if (existing is not null)
        {
            var running = existing.State == MachineState.Running;
            var difference = kept
                ? await backend.DifferenceAsync(existing, want, decision, ct)
                : !running ? "not running"
                : await backend.DifferenceAsync(existing, want, decision, ct);
            if (difference is null && running && MachineProfile.HasNetworkSocket(workspace) && !egress.IsListening(workspace)) difference = "no network socket of this start";
            if (difference is not null && running && busy)
            {
                log.LogWarning("The container for {Workspace} differs from the seal ({Difference}) while commands run in it; starting nothing in it", workspace, difference);
                throw new InvalidOperationException("The workspace's container differs from the seal; it is replaced once its commands have ended.");
            }
            if (difference is null && kept)
            {
                if (!running) return await WakeAsync(want, existing.Id, decision, ct);
                // With a command in flight, its processes count: a busy machine is not a fork bomb's leftovers.
                if (busy || !await backend.OutOfProcessIdsAsync(existing.Id, settings.PidsLimit - PidsHeadroom, ct)) return HeldRunning(workspace, existing);
                log.LogWarning("Restarting the machine for {Workspace}: out of process ids", workspace);
                if (!await backend.StopConfirmedAsync(existing.Id, workspace)) throw new InvalidOperationException(RestartFailed);
                _admission.Release(workspace);
                return await WakeAsync(want, existing.Id, decision, ct);
            }
            // With a command in flight, its processes count: a busy machine is not a fork bomb's leftovers.
            if (difference is null && !busy && await backend.OutOfProcessIdsAsync(existing.Id, settings.PidsLimit / 2, ct)) difference = "out of process ids";
            if (difference is null) return HeldRunning(workspace, existing);
            log.LogWarning("Replacing the container for {Workspace}: {Difference}", workspace, difference);
            if (!await backend.RemoveAsync(existing.Id, workspace))
            {
                // Not confirmed gone: a machine that still runs keeps its memory (nothing else holds it now), and no second one is made
                // beside it, which would only be refused and then release that memory.
                if (running) HoldRunning(workspace, existing);
                throw new InvalidOperationException(PreemptFailed);
            }
            Gone(workspace, For(workspace));
        }
        return await CreateAsync(want, decision, ct);
    }

    /// <summary>
    /// The id of a running machine a command is to use, its memory held: a machine whose make or start threw while it ran on (a backend
    /// that could not confirm it stopped) runs with no reservation, which is held here, without a check, as one found at the start is.
    /// </summary>
    private string HeldRunning(string key, MachineLook existing)
    {
        HoldRunning(key, existing);
        return existing.Id;
    }

    private void HoldRunning(string key, MachineLook existing)
    {
        if (_admission.HoldIfMissing(key, existing.ReservedBytes > 0 ? existing.ReservedBytes : backend.ReserveBytes))
            log.LogWarning("Holding the memory of the machine for {Workspace}, which runs with none reserved", key);
    }

    /// <summary>
    /// Makes and starts the key's machine, under its lock: its memory reserved first (<see cref="MachineAdmission.Reserve"/>, which
    /// refuses before anything is made), then the backend's create, which makes the key's socket (<see cref="EnsureSocketAsync"/>)
    /// before the machine. A failure releases the memory; the backend has removed what it made, unless it could not confirm its
    /// machine stopped: one that runs on keeps its memory (<see cref="RunsOnAsync"/>).
    /// </summary>
    private async Task<string> CreateAsync(MachineWant want, IDecision decision, CancellationToken ct)
    {
        _admission.Reserve(want.Key, backend.ReserveBytes);
        try
        {
            return await backend.CreateAsync(want, decision, () => EnsureSocketAsync(want.Key, ct), ct);
        }
        catch
        {
            if (await RunsOnAsync(want.Key)) log.LogWarning("The machine for {Workspace} runs on after its make failed; its memory stays held", want.Key);
            else
            {
                _admission.Release(want.Key);
                // A refused key (a quarantine) is left no socket by the make that made one before it was refused.
                if (backend.Refuses(want.Key)) await CloseSocketAsync(want.Key);
            }
            throw;
        }
    }

    /// <summary>
    /// Whether the key's machine runs, or cannot be said not to, as the backend says (within <see cref="RemoveTimeout"/>), after a make
    /// that threw: a backend that could not confirm the machine stopped (its removal timed out) leaves it running, and releasing its
    /// memory then would leave it unreserved for good. An answer that fails or times out is taken as running: a memory held for nothing
    /// is released by the idle pass (<see cref="ReconcileAdmissionAsync"/>), one released for a machine that runs is not.
    /// </summary>
    private async Task<bool> RunsOnAsync(string key)
    {
        try
        {
            using var bound = new CancellationTokenSource(RemoveTimeout, time);
            return await backend.RunsAfterFailedMakeAsync(key, bound.Token);
        }
        catch (Exception e)
        {
            log.LogWarning("Could not tell whether the machine for {Workspace} runs after its make failed: {ExceptionType}", key, e.GetType().Name);
            return true;
        }
    }

    /// <summary>The key's network socket, made before its machine is (but for a scratch key, which has none): the machine binds its folder.</summary>
    private async Task EnsureSocketAsync(string workspace, CancellationToken ct)
    {
        if (MachineProfile.HasNetworkSocket(workspace)) await egress.EnsureAsync(workspace, ct);
    }

    /// <summary>
    /// Starts a kept machine that matches, under the key's lock: its memory reserved, a socket of this start made (the machine
    /// binds its folder when it starts), then the start. A machine that cannot start (<see cref="MachineCannotStartException"/>) is
    /// replaced once (<see cref="ReplaceAsync"/>); a failure of the replacement is the error. A socket that cannot be made is the
    /// command's error, and the machine is left as it is.
    /// </summary>
    private async Task<string> WakeAsync(MachineWant want, string id, IDecision decision, CancellationToken ct)
    {
        _admission.Reserve(want.Key, backend.ReserveBytes);
        // Before the try: a socket that cannot be made (a full disk, the folder's permissions) is not a machine that cannot
        // boot, and must not cost the person what is installed in it. The command fails with it. A refused key gets none: its start
        // throws at once, and nothing may listen under its key.
        try
        {
            if (!backend.Refuses(want.Key)) await EnsureSocketAsync(want.Key, ct);
        }
        catch
        {
            _admission.Release(want.Key);
            throw;
        }
        try
        {
            await backend.StartAsync(id, want, decision, ct);
        }
        catch (MachineCannotStartException)
        {
            return await ReplaceAsync(want, id, decision, ct);
        }
        catch
        {
            // A start that quarantined the machine (or found it quarantined): its VMM is ended, so its socket goes. The memory is as
            // it was for any failed start: the idle pass releases it (ReconcileAdmissionAsync) once no machine runs.
            if (backend.Refuses(want.Key) && !await RunsOnAsync(want.Key)) await CloseSocketAsync(want.Key);
            throw;
        }
        log.LogInformation("Woke the machine for {Workspace}", want.Key);
        return id;
    }

    /// <summary>Removes a kept machine that cannot run and makes a new one, under the key's lock. The workspace's files stay; its layer goes.</summary>
    private async Task<string> ReplaceAsync(MachineWant want, string id, IDecision decision, CancellationToken ct)
    {
        if (!await backend.RemoveAsync(id, want.Key)) throw new InvalidOperationException(PreemptFailed);
        Gone(want.Key, For(want.Key));
        return await CreateAsync(want, decision, ct);
    }

    /// <summary>
    /// For a command whose exec could not be made in the kept machine <paramref name="id"/> because it is not running (it stopped
    /// as it woke, its command unable to start, or since): under the key's lock, replaces it once and returns the new id (a backend
    /// that <see cref="IMachineBackend.WakesAHealedMachine"/> starts a machine that matches again instead, its layer kept); or the
    /// id of the running machine another command already put in its place. Null when there is nothing to do here: not a kept
    /// key, the machine is gone (a delete) or running, or an exclusive or preempt is holding the key (a restore must not run
    /// beside a new machine); the caller's error then stands.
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
            var existing = await backend.LookAsync(workspace, ct);
            if (existing is null) return null;
            if (existing.State == MachineState.Running) return existing.Id == id ? null : existing.Id;
            if (existing.Id != id) return null;
            var want = Want(workspace, FlagFor(workspace, existing));
            var decision = backend.Begin(pass: false);
            if (backend.WakesAHealedMachine && await backend.DifferenceAsync(existing, want, decision, ct) is null)
            {
                // Its layer is kept (one that differs from what is wanted is replaced as ever): the start replaces the machine only by the backend's own rules.
                log.LogWarning("The machine for {Workspace} is not running under a command; starting it again", workspace);
                return await WakeAsync(want, id, decision, ct);
            }
            log.LogWarning("The machine for {Workspace} is not running under a command; replacing it", workspace);
            return await ReplaceAsync(want, id, decision, ct);
        }
        finally
        {
            w.Container.Release();
        }
    }

    /// <summary>The key's machine is gone: its memory is released and its layer's size forgotten.</summary>
    private void Gone(string workspace, Workspace w)
    {
        _admission.Release(workspace);
        lock (w) w.LayerBytes = null;
    }

    /// <summary>
    /// Closes the key's network socket and deletes its folder. Only once its machine is confirmed gone, and while no new
    /// one can be made (under the key's lock, or a preempt's hold): a machine still running would keep a bind to a
    /// deleted folder. A failure is logged and does not stop the caller: the next <see cref="EgressSockets.EnsureAsync"/>
    /// or the next start's sweep replaces what is left.
    /// </summary>
    public async Task CloseSocketAsync(string workspace)
    {
        if (!MachineProfile.HasNetworkSocket(workspace)) return;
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

    /// <summary>A workspace key's state. The fields are read and written under <c>lock (this)</c>.</summary>
    private sealed class Workspace
    {
        /// <summary>Held while the machine is looked at, made, replaced or removed.</summary>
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

    /// <summary>
    /// The fallback for a command that could not be stopped on its own (its process group killed, or none known):
    /// removes the machine only when that command, counted in flight by <see cref="UseAsync"/>, is the only one in
    /// it, decided under the key's lock so no command can join in the meantime. With other commands in flight the
    /// machine stays; a leftover runaway is caught by the pids check or the idle reap once the workspace is quiet.
    /// Waiting for the lock is bounded by <see cref="RemoveTimeout"/> (a lock held that long means a command is getting
    /// ready, so the workspace is not quiet). A kept machine (<see cref="Persists"/>) is stopped instead, once the backend
    /// confirms it, which keeps its layer.
    /// </summary>
    /// <returns>True when the machine was removed (or the kept machine stopped).</returns>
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
                if (!await backend.StopConfirmedAsync(id, workspace)) return false;
                _admission.Release(workspace);
                return true;
            }
            if (!await backend.RemoveAsync(id, workspace)) return false;
            Gone(workspace, w);
            return true;
        }
        finally
        {
            w.Container.Release();
        }
    }
}
