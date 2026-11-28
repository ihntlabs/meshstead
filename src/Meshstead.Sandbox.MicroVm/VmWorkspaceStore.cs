using System.Collections.Concurrent;
using Meshstead.GuestProtocol;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Logging;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>What a backup's copy of one workspace did (<see cref="VmWorkspaceStore.BackupCopyAsync"/>).</summary>
internal enum BackupCopyOutcome { Copied, Unchanged, Skipped, Failed }

/// <summary>A backup's copy of one workspace: what it did, and the image's size and modification time as it read them before the copy.</summary>
internal sealed record BackupCopyResult(BackupCopyOutcome Outcome, long ImageBytes, DateTime Modified);

/// <summary>How a guest's freeze of its workspace ended (<see cref="IGuestFreeze.FreezeAsync"/>).</summary>
internal enum FreezeOutcome
{
    /// <summary>The workspace is frozen: it writes nothing until it is thawed.</summary>
    Frozen,
    /// <summary>The workspace was not frozen by this freeze (the sync or the freeze said no, or the freeze was never asked for).</summary>
    NotFrozen,
    /// <summary>The freeze was asked for and its end was never seen: it may still freeze the workspace, so it is thawed all the same.</summary>
    Unknown,
}

/// <summary>A running guest's workspace, frozen and thawed by root execs from its read-only lower (<see cref="MicroVmBackend"/>).</summary>
internal interface IGuestFreeze
{
    /// <summary>
    /// <c>sync -f</c>, then <c>fsfreeze -f</c> on the workspace, within the shorter of <paramref name="ct"/> (the caller's
    /// bound) and <see cref="MicroVmBackend.FreezeTimeout"/> (the separate safety bound). A caller's cancellation throws
    /// <see cref="OperationCanceledException"/> (the freeze is then NotFrozen-or-never-asked, so there is nothing to thaw);
    /// when <see cref="FreezeMayBeInFlight"/> is true the freeze request itself may have reached the guest before the
    /// cancellation, so the workspace may be frozen even though nothing answered.
    /// </summary>
    Task<FreezeOutcome> FreezeAsync(CancellationToken ct);

    /// <summary>Whether a freeze request was issued to the guest that may still freeze the workspace (its end was never seen).</summary>
    bool FreezeMayBeInFlight { get; }

    /// <summary>
    /// <c>fsfreeze -u</c> on the workspace, within <see cref="MicroVmBackend.FreezeTimeout"/>. False when it did not answer that it
    /// thawed: the machine's VMM has then been killed, so its workspace is never left frozen, and the key's next command boots it again.
    /// </summary>
    Task<bool> ThawAsync();
}

/// <summary>What the workspaces need of their machines (<see cref="MicroVmBackend"/>).</summary>
internal interface IMachineHold
{
    /// <summary>
    /// Runs <paramref name="work"/> under the key's machine gate, so no boot, stop or removal of its machine runs meanwhile, with its
    /// guest when its VMM runs (a stuck one included), or null when no VMM of the key runs (its disks are then nobody's but the caller's).
    /// </summary>
    Task<T> HoldAsync<T>(string key, Func<IGuestFreeze?, Task<T>> work, CancellationToken ct);
}

/// <summary>
/// The microVMs' workspaces: each key's files are its own sparse ext4 image, <c>&lt;vm&gt;/k/&lt;id16&gt;/disks/workspace.img</c>, with the
/// key stored beside it in <c>host/key</c> (the folder's name is a hash, so the stored key is what says whose it is, and it is compared
/// on every open). A workspace's lifetime is not its machine's: <see cref="DeleteAsync"/> is the only thing that removes the image,
/// the key or <c>host/checkpoints/</c>; removing a machine removes its layer and its record only. The host never mounts, checks or
/// reads an image a guest has written: an image is bytes to it, copied whole.
/// <para>
/// Undo points are whole copies of the image, <c>host/checkpoints/&lt;id&gt;.img</c>, each made by the one copy primitive,
/// <see cref="FrozenCopyAsync"/> (the daily backup copy is to reuse it): under the key's machine gate, a running guest's workspace frozen
/// for the copy and always thawed. No VMM's landlock rules reach <c>host/</c>, so no guest can read, change or delete an undo point. A
/// restore copies an undo point over the image by a rename, so the key always has a <c>workspace.img</c>, the old one or the new one.
/// The one undo point a restore makes of the present state, its "before undo" point, is not a copy at all:
/// <see cref="LinkBeforeUndoAsync"/> hard-links the image itself (the plan's §5 undo), sharing its inode — the rename leaves that inode
/// as the redo, and undoing it is putting it back.
/// Every copy is written as <c>&lt;name&gt;.partial</c> first; a <c>.partial</c> is swept at every copy and when the service starts
/// (<see cref="SweepUnfinishedCopies"/>), and never has the final name. Below <see cref="FreeFloorGb"/> free on the VM folder's file
/// system no copy is made.
/// </para>
/// </summary>
internal sealed class VmWorkspaceStore(
    SandboxSettings settings,
    string vmDirectory,
    IMachineHold machines,
    IRunnerDelays delays,
    TimeProvider time,
    Func<string, long> freeBytes,
    ILogger log) : IWorkspaceStore, IHardLinkBeforeUndo
{
    public const string DiskMissing = "This workspace's disk is missing; restore an undo point or delete the workspace.";

    /// <summary>The free space (GiB) on the VM folder's file system below which no undo point is taken.</summary>
    public const int FreeFloorGb = 5;

    /// <summary>The program that copies an image: sparse, and a reflink where the file system has them. Absolute: nothing the service runs resolves through PATH.</summary>
    public const string Cp = "/usr/bin/cp";

    /// <summary>The program that reads a file's allocated blocks (a backup's disk budget): absolute, as <see cref="Cp"/>.</summary>
    public const string Stat = "/usr/bin/stat";

    /// <summary>A backup's copy of the image, in the key's <c>host/</c>, until it is renamed into the backups' staging folder.</summary>
    public const string BackupCopyName = "backup";

    /// <summary>The program that hard-links one file to another name (a restore's "before undo" point): absolute, as <see cref="Cp"/>.</summary>
    public const string Ln = "/usr/bin/ln";

    /// <summary>The status's warning below the floor.</summary>
    public static string FloorWarning(long freeBytes) =>
        $"The disk that holds the machines has {Math.Max(0, freeBytes) / GiB} GB free; undo points are not taken below {FreeFloorGb} GB.";

    private const long GiB = 1L << 30;
    private const string Partial = ".partial";
    private const UnixFileMode Mode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>One workspace call at a time per key (the host's checkpoint path makes the workspace outside the key's lock).</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    private MachineFolders For(string key) => MachineFolders.For(vmDirectory, settings.Prefix, key);

    private SemaphoreSlim Gate(string id16) => _gates.GetOrAdd(id16, _ => new SemaphoreSlim(1, 1));

    /// <summary>An undo point's image. The id is checked here as well as by the host: only a valid one ever names a file.</summary>
    private static string CheckpointImage(MachineFolders folders, string id) =>
        CheckpointId.IsValid(id) ? Path.Combine(folders.Checkpoints, id + ".img") : throw new ArgumentException("That is not a checkpoint id.", nameof(id));

    /// <summary>Every key with a workspace folder of this install's (its stored key hashes to the folder's name under this prefix).</summary>
    public Task<IReadOnlyList<string>> KeysAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([.. OwnFolders().Select(f => f.Key)]);

    private IEnumerable<(MachineFolders Folders, string Key)> OwnFolders()
    {
        var k = Path.Combine(vmDirectory, "k");
        if (!Directory.Exists(k)) yield break;
        foreach (var folder in Directory.EnumerateDirectories(k))
        {
            var name = Path.GetFileName(folder);
            if (!MachineFolders.IsId16(name)) continue;
            var folders = MachineFolders.ForId(vmDirectory, name);
            if (OwnKey(folders) is { } key) yield return (folders, key);
        }
    }

    /// <summary>The key a machine folder stores, when it is a valid key whose folder under this prefix is this one; null otherwise.</summary>
    internal string? OwnKey(MachineFolders folders)
    {
        try
        {
            return MachineKeyFile.Read(folders) is { } key && MachineFolders.Id16Of(settings.Prefix, key) == folders.Id16 ? key : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ForeignMachineFolderException)
        {
            return null;
        }
    }

    public Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        var folders = For(key);
        MachineKeyFile.Check(folders, key);
        return Task.FromResult(File.Exists(folders.WorkspaceImage));
    }

    /// <summary>
    /// The key's folders, its stored key, its undo points' folder and its workspace image, each made unless it is there. A fresh image is
    /// made only for a key with no workspace state at all: an image missing beside undo points or a <c>.partial</c> is
    /// <see cref="DiskMissing"/>, never an empty disk.
    /// </summary>
    public async Task EnsureAsync(string key, CancellationToken ct)
    {
        var folders = For(key);
        var gate = Gate(folders.Id16);
        await gate.WaitAsync(ct);
        try
        {
            folders.Create();
            if (!MachineKeyFile.Check(folders, key)) MachineKeyFile.Write(folders, key);
            MakeFolder(folders.Checkpoints);
            if (File.Exists(folders.WorkspaceImage)) return;
            if (HasWorkspaceState(folders)) throw new InvalidOperationException(DiskMissing);
            await MachineFolders.CreateSparseExt4(folders.WorkspaceImage, settings.WorkspaceDiskGb, GuestUsers.Agent, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Whether the key has an undo point (a whole one or one cut short) or a copy of its image cut short: workspace state, beside its image.</summary>
    internal static bool HasWorkspaceState(MachineFolders folders) =>
        File.Exists(folders.WorkspaceImage + Partial)
        || (Directory.Exists(folders.Checkpoints) && Directory.EnumerateFileSystemEntries(folders.Checkpoints).Any());

    /// <summary>
    /// Deletes the key's workspace: its undo points, its image, its quarantine, what is left in its socket folder, its stored key, then its folders. Its
    /// machine must be gone (its record and its layer removed first: <see cref="MicroVmBackend.RemoveAsync"/>); a folder that still holds
    /// anything else is left, and that is an error. A key with no folder is not an error.
    /// </summary>
    public async Task DeleteAsync(string key, CancellationToken ct)
    {
        var folders = For(key);
        var gate = Gate(folders.Id16);
        await gate.WaitAsync(ct);
        try
        {
            if (!Directory.Exists(folders.Root)) return;
            MachineKeyFile.Check(folders, key);
            if (File.Exists(folders.RecordFile)) throw new InvalidOperationException("The workspace's machine is still there, so its workspace was not deleted.");
            if (Directory.Exists(folders.Checkpoints)) Directory.Delete(folders.Checkpoints, recursive: true);
            File.Delete(folders.WorkspaceImage + Partial);
            File.Delete(folders.WorkspaceImage);
            File.Delete(folders.BootSecretImage);
            File.Delete(folders.CompromisedFile + Partial);
            File.Delete(folders.CompromisedFile);
            // The socket folder's own entries (the VMM's stale socket, the closed network socket): unlinked, never followed.
            if (Directory.Exists(folders.Sock))
                foreach (var entry in Directory.EnumerateFileSystemEntries(folders.Sock))
                    if (new FileInfo(entry).LinkTarget is not null || !Directory.Exists(entry)) File.Delete(entry);
            File.Delete(Path.Combine(folders.Host, BackupCopyName) + Partial);
            File.Delete(Path.Combine(folders.Host, BackupCopyName));
            File.Delete(folders.KeyFile + Partial);
            File.Delete(folders.KeyFile);
            foreach (var folder in new[] { folders.Sock, folders.Disks, folders.Host, folders.Root })
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// A frozen copy of the workspace to undo point <paramref name="name"/> (<see cref="FrozenCopyAsync"/>); then, with
    /// <paramref name="keep"/> above 0, the undo points older than <paramref name="maxAgeMinutes"/> and all but the newest
    /// <paramref name="keep"/> are dropped (by their files' times, as the container backend's are).
    /// </summary>
    public async Task<SnapshotResult> SnapshotAsync(string key, string name, bool replace, int keep, int maxAgeMinutes, TimeSpan limit, CancellationToken ct)
    {
        var folders = For(key);
        var target = CheckpointImage(folders, name);
        var made = await FrozenCopyAsync(key, target, replace, limit, ct);
        if (made.Outcome == SnapshotOutcome.Made && keep > 0) await PruneAsync(folders, target, keep, maxAgeMinutes);
        return made;
    }

    /// <summary>
    /// The one copy primitive: the key's workspace image as it is now, whole, to <paramref name="target"/> (a file in the key's
    /// <c>host/</c>), within <paramref name="limit"/>. Under the key's machine gate (<see cref="IMachineHold"/>; the host holds its
    /// commands out meanwhile), so no boot, stop or removal of the machine runs during it, and a sleeping machine cannot wake.
    /// <list type="bullet">
    /// <item>A running guest's workspace is synced and frozen first (<see cref="IGuestFreeze"/>): a freeze that fails or does not answer
    /// copies nothing (a running, unfrozen disk is never copied). A sleeping machine's image is copied as it is.</item>
    /// <item>The copy is <c>cp --reflink=auto --sparse=always</c> to <c>&lt;target&gt;.partial</c>, then fsynced.</item>
    /// <item>The guest is thawed after the copy, whether it worked, failed or ran out of time; a thaw that fails kills the VMM (never left
    /// frozen), and its copy is dropped: the workspace may have been thawed under it.</item>
    /// <item>Only then is the copy renamed to <paramref name="target"/> and its folder fsynced.</item>
    /// </list>
    /// <see cref="SnapshotOutcome.AlreadyThere"/> when <paramref name="target"/> is there and <paramref name="replace"/> is false;
    /// <see cref="SnapshotOutcome.Failed"/> below the free-space floor, with no image, or when the freeze, the copy or the thaw failed;
    /// <see cref="SnapshotOutcome.TimedOut"/> past <paramref name="limit"/>. A cancelled <paramref name="ct"/> throws. No
    /// <c>.partial</c> is left by any of them.
    /// </summary>
    public async Task<SnapshotResult> FrozenCopyAsync(string key, string target, bool replace, TimeSpan limit, CancellationToken ct)
    {
        var folders = For(key);
        MachineKeyFile.Check(folders, key);
        using var bound = new CancellationTokenSource(limit, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);
        try
        {
            return await machines.HoldAsync(key, async guest =>
            {
                var gate = Gate(folders.Id16);
                await gate.WaitAsync(linked.Token);
                try
                {
                    return await CopyHeldAsync(folders, key, guest, target, replace, linked.Token);
                }
                finally
                {
                    gate.Release();
                }
            }, linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("A copy of the workspace for {Workspace} ran out of time", key);
            return new SnapshotResult(SnapshotOutcome.TimedOut, null);
        }
    }

    private async Task<SnapshotResult> CopyHeldAsync(MachineFolders folders, string key, IGuestFreeze? guest, string target, bool replace, CancellationToken ct)
    {
        if (!replace && File.Exists(target)) return new SnapshotResult(SnapshotOutcome.AlreadyThere, null);
        var folder = Path.GetDirectoryName(target)!;
        MakeFolder(folder);
        SweepPartials(folder);
        if (!File.Exists(folders.WorkspaceImage))
        {
            log.LogWarning("A copy of the workspace for {Workspace} was not made: its disk is missing", key);
            return new SnapshotResult(SnapshotOutcome.Failed, null);
        }
        if (BelowFloor(out var free))
        {
            log.LogWarning("A copy of the workspace for {Workspace} was not made: {Warning}", key, FloorWarning(free));
            return new SnapshotResult(SnapshotOutcome.Failed, null);
        }

        var partial = target + Partial;
        SnapshotResult? failed = null;
        var thaw = false;
        try
        {
            if (guest is not null)
            {
                FreezeOutcome frozen;
                try
                {
                    frozen = await guest.FreezeAsync(ct);
                }
                catch (Exception) when (ct.IsCancellationRequested)
                {
                    // The caller ran out of time. Whatever the transport surfaced the in-flight freeze request as — a
                    // cancelled read answers OperationCanceledException, a socket dying answers IOException or
                    // SocketException — the request itself may have reached the guest and may freeze the workspace a
                    // moment later: thaw it below before the caller's timeout is reported, so a guest is never left
                    // frozen (and a later write never hangs on one).
                    if (guest.FreezeMayBeInFlight) thaw = true;
                    ct.ThrowIfCancellationRequested();
                    throw; // unreachable: the filter says the caller is cancelled.
                }
                // A freeze whose end was not seen may still have frozen the workspace: it is thawed all the same.
                thaw = frozen != FreezeOutcome.NotFrozen;
                if (frozen != FreezeOutcome.Frozen)
                {
                    log.LogWarning("A copy of the workspace for {Workspace} was not made: its guest did not freeze it", key);
                    failed = new SnapshotResult(SnapshotOutcome.Failed, null);
                }
            }
            if (failed is null)
            {
                await delays.AtCopyStepAsync(CopyStep.Ready).WaitAsync(ct);
                await CopyToPartialAsync(folders.WorkspaceImage, partial, ct);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning("A copy of the workspace for {Workspace} failed: {ExceptionType}", key, e.GetType().Name);
            failed = new SnapshotResult(SnapshotOutcome.Failed, (e as CopyFailedException)?.Exit);
        }
        finally
        {
            // Never left frozen: after a copy that worked, failed or ran out of time alike. The thaw has its own bound, whatever the caller's.
            if (thaw && !await guest!.ThawAsync())
            {
                DeleteQuietly(partial);
                failed ??= new SnapshotResult(SnapshotOutcome.Failed, null);
            }
        }
        if (failed is { } no) return no;
        try
        {
            await RenameAsync(partial, target);
        }
        catch (IOException e)
        {
            log.LogWarning("A copy of the workspace for {Workspace} could not be put in place: {ExceptionType}", key, e.GetType().Name);
            return new SnapshotResult(SnapshotOutcome.Failed, null);
        }
        return new SnapshotResult(SnapshotOutcome.Made, 0);
    }

    /// <summary>
    /// Puts undo point <paramref name="id"/> back as the workspace, within <paramref name="limit"/>; its machine must not be running
    /// (the host's preempt has confirmed it off). The undo point is copied to <c>disks/workspace.img.partial</c> and fsynced, then
    /// renamed over <c>workspace.img</c>, and the folder fsynced: the key always has an image, the old one until the rename and the new
    /// one from it, so a restore is never half done. <see cref="RestoreOutcome.Failed"/> (nothing changed) for any failure before the
    /// rename, a running VMM of the key's included; once renamed it is <see cref="RestoreOutcome.Restored"/>.
    /// </summary>
    public async Task<RestoreResult> RestoreAsync(string key, string id, TimeSpan limit)
    {
        var folders = For(key);
        var source = CheckpointImage(folders, id);
        using var bound = new CancellationTokenSource(limit, time);
        try
        {
            MachineKeyFile.Check(folders, key);
            return await machines.HoldAsync(key, async guest =>
            {
                // A VMM of the key's (a stuck one included) may still write the image: nothing is changed under it.
                if (guest is not null)
                {
                    log.LogError("Restore in {Workspace}: its machine is running, so its workspace was not changed", key);
                    return new RestoreResult(RestoreOutcome.Failed, 1);
                }
                var gate = Gate(folders.Id16);
                await gate.WaitAsync(bound.Token);
                try
                {
                    if (!File.Exists(source)) return new RestoreResult(RestoreOutcome.NotThere, 3);
                    var partial = folders.WorkspaceImage + Partial;
                    await delays.AtCopyStepAsync(CopyStep.Ready).WaitAsync(bound.Token);
                    await CopyToPartialAsync(source, partial, bound.Token);
                    await RenameAsync(partial, folders.WorkspaceImage);
                    return new RestoreResult(RestoreOutcome.Restored, 0);
                }
                finally
                {
                    gate.Release();
                }
            }, bound.Token);
        }
        catch (Exception e)
        {
            // Every failure before the rename: the .partial is gone (CopyToPartialAsync, RenameAsync), the image is the one it was.
            log.LogError("Restore in {Workspace}: the undo point could not be put back: {ExceptionType}", key, e.GetType().Name);
            return new RestoreResult(RestoreOutcome.Failed, (e as CopyFailedException)?.Exit ?? 1);
        }
    }

    /// <summary>
    /// The restore's "before undo" point as a hard link of the workspace's own image (the plan's §5 undo), within
    /// <paramref name="limit"/> — no copy: the point shares the image's inode, which the restore's rename then leaves as the
    /// redo. The key's machine must not be running (a VMM of it may still write the image, so a link of a moving file is
    /// refused). Durability: the image is fsynced first, the link lands by a rename of its own <c>.partial</c> name, and the
    /// checkpoints folder is fsynced; there is never a moment without the image, and none where the point names a half-made
    /// link. <see cref="SnapshotOutcome.AlreadyThere"/> when <paramref name="name"/> is there and <paramref name="replace"/>
    /// is false (a copy a crashed restore left is the way back from that undo, and is kept);
    /// <see cref="SnapshotOutcome.Failed"/> when the image is missing, the machine runs, or the link could not be made;
    /// <see cref="SnapshotOutcome.TimedOut"/> past <paramref name="limit"/>. A cancelled <paramref name="ct"/> throws.
    /// </summary>
    public async Task<SnapshotResult> LinkBeforeUndoAsync(string key, string name, bool replace, TimeSpan limit, CancellationToken ct)
    {
        var folders = For(key);
        var target = CheckpointImage(folders, name);
        using var bound = new CancellationTokenSource(limit, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);
        try
        {
            return await machines.HoldAsync(key, async guest =>
            {
                // A VMM of the key's (a stuck one included) may still write the image: the link must be of a file at rest.
                if (guest is not null)
                {
                    log.LogError("The before-undo link in {Workspace} was not made: its machine is running", key);
                    return new SnapshotResult(SnapshotOutcome.Failed, null);
                }
                var gate = Gate(folders.Id16);
                await gate.WaitAsync(linked.Token);
                try
                {
                    if (!File.Exists(folders.WorkspaceImage))
                    {
                        log.LogWarning("The before-undo link for {Workspace} was not made: its disk is missing", key);
                        return new SnapshotResult(SnapshotOutcome.Failed, null);
                    }
                    if (!replace && File.Exists(target)) return new SnapshotResult(SnapshotOutcome.AlreadyThere, null);
                    MakeFolder(folders.Checkpoints);
                    SweepPartials(folders.Checkpoints);
                    // The link shares the image's inode, so the image itself is on the disk first.
                    MachineFolders.FsyncFile(folders.WorkspaceImage);
                    var partial = target + Partial;
                    DeleteQuietly(partial);
                    var link = await HostCommand.RunAsync(Ln, ["--", folders.WorkspaceImage, partial], Timeout.InfiniteTimeSpan, linked.Token);
                    if (link.ExitCode != 0) throw new CopyFailedException(link.ExitCode);
                    await RenameAsync(partial, target);
                    // The link has its own name: a fault in this later step (a test's hold is released, never thrown) is
                    // logged only, as every post-commit step.
                    try
                    {
                        await delays.AtCopyStepAsync(CopyStep.Linked);
                    }
                    catch (Exception e)
                    {
                        log.LogWarning("A step after the before-undo link failed, but the link itself is in place: {ExceptionType}", e.GetType().Name);
                    }
                    return new SnapshotResult(SnapshotOutcome.Made, 0);
                }
                finally
                {
                    gate.Release();
                }
            }, linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("The before-undo link for {Workspace} ran out of time", key);
            return new SnapshotResult(SnapshotOutcome.TimedOut, null);
        }
    }

    /// <summary>Whether undo point <paramref name="id"/> is there. A folder that is not the key's is refused; one that cannot be looked at throws.</summary>
    public Task<bool> HasAsync(string key, string id, TimeSpan limit, CancellationToken ct)
    {
        var folders = For(key);
        MachineKeyFile.Check(folders, key);
        return Task.FromResult(File.Exists(CheckpointImage(folders, id)));
    }

    public Task<bool> HasStorageAsync(string key, CancellationToken ct)
    {
        var folders = For(key);
        MachineKeyFile.Check(folders, key);
        return Task.FromResult(File.Exists(folders.WorkspaceImage) && Directory.Exists(folders.Checkpoints));
    }

    /// <summary>Removes the named undo points' images (each name once); 0 when done, 1 when one could not be removed.</summary>
    public async Task<int> DeleteCheckpointsAsync(string key, IReadOnlyList<string> names, TimeSpan limit, CancellationToken ct)
    {
        var folders = For(key);
        var paths = names.Distinct(StringComparer.Ordinal).Select(n => CheckpointImage(folders, n)).ToList();
        MachineKeyFile.Check(folders, key);
        var gate = Gate(folders.Id16);
        using var bound = new CancellationTokenSource(limit, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);
        await gate.WaitAsync(linked.Token);
        try
        {
            foreach (var path in paths) File.Delete(path);
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Removing undo points of {Workspace} failed: {ExceptionType}", key, e.GetType().Name);
            return 1;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The service's start, before anything runs: every copy a crash cut short in this install's folders goes (a restore's
    /// <c>workspace.img.partial</c>, an undo point's <c>.partial</c>). Finished copies have their own names and stay.
    /// </summary>
    public void SweepUnfinishedCopies()
    {
        foreach (var (folders, _) in OwnFolders())
        {
            DeleteQuietly(folders.WorkspaceImage + Partial);
            if (Directory.Exists(folders.Checkpoints)) SweepPartials(folders.Checkpoints);
            DeleteQuietly(Path.Combine(folders.Host, BackupCopyName));
            DeleteQuietly(Path.Combine(folders.Host, BackupCopyName) + Partial);
        }
    }

    /// <summary>
    /// A night's copy of the key's workspace (WorkspaceBackups), to <paramref name="staged"/> (a file in the backups' staging folder, on
    /// this file system). Under the key's machine hold and then its gate, in that order, as <see cref="FrozenCopyAsync"/> takes them (it
    /// calls the held copy itself, never <see cref="FrozenCopyAsync"/> from inside them), within <paramref name="limit"/>:
    /// <list type="bullet">
    /// <item>A key that is no longer this install's, or has no disk, is <see cref="BackupCopyOutcome.Failed"/> and nothing is made.</item>
    /// <item>When no machine runs for it and <paramref name="unchanged"/> says its image's size and time are the last copy's, it is
    /// <see cref="BackupCopyOutcome.Unchanged"/> with no copy (decided under the locks, so no wake can write meanwhile).</item>
    /// <item>When <paramref name="roomFor"/> refuses the image's allocated bytes it is <see cref="BackupCopyOutcome.Skipped"/>.</item>
    /// <item>Otherwise the frozen copy (undo's, with its freeze, thaw and kill rules) is made to <c>host/backup</c> and renamed to
    /// <paramref name="staged"/> with <c>rename(2)</c>.</item>
    /// </list>
    /// The size and time are read before the copy: a write after that read makes the next night's read differ, so it is copied again.
    /// </summary>
    public async Task<BackupCopyResult> BackupCopyAsync(string key, string staged, Func<long, DateTime, bool> unchanged, Func<long, bool> roomFor,
        TimeSpan limit, CancellationToken ct)
    {
        var folders = For(key);
        var copy = Path.Combine(folders.Host, BackupCopyName);
        using var bound = new CancellationTokenSource(limit, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);
        try
        {
            return await machines.HoldAsync(key, async guest =>
            {
                var gate = Gate(folders.Id16);
                await gate.WaitAsync(linked.Token);
                try
                {
                    if (OwnKey(folders) != key || !File.Exists(folders.WorkspaceImage)) return new BackupCopyResult(BackupCopyOutcome.Failed, 0, default);
                    var image = new FileInfo(folders.WorkspaceImage);
                    var (size, modified) = (image.Length, image.LastWriteTimeUtc);
                    if (guest is null && unchanged(size, modified)) return new BackupCopyResult(BackupCopyOutcome.Unchanged, size, modified);
                    if (!roomFor(await AllocatedBytesAsync(folders.WorkspaceImage, linked.Token)))
                        return new BackupCopyResult(BackupCopyOutcome.Skipped, size, modified);
                    var made = await CopyHeldAsync(folders, key, guest, copy, replace: true, linked.Token);
                    if (made.Outcome != SnapshotOutcome.Made)
                    {
                        DeleteQuietly(copy);
                        return new BackupCopyResult(BackupCopyOutcome.Failed, size, modified);
                    }
                    try
                    {
                        MachineFolders.RenameSameFileSystem(copy, staged);
                    }
                    catch (IOException e)
                    {
                        log.LogWarning("A backup copy of {Workspace} could not be staged: {Message}", key, e.Message);
                        DeleteQuietly(copy);
                        return new BackupCopyResult(BackupCopyOutcome.Failed, size, modified);
                    }
                    return new BackupCopyResult(BackupCopyOutcome.Copied, size, modified);
                }
                finally
                {
                    gate.Release();
                }
            }, linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("A backup copy of {Workspace} ran out of time", key);
            DeleteQuietly(copy);
            return new BackupCopyResult(BackupCopyOutcome.Failed, 0, default);
        }
    }

    /// <summary>A file's allocated bytes (its blocks, not its length: an image is sparse).</summary>
    internal static async Task<long> AllocatedBytesAsync(string path, CancellationToken ct)
    {
        var stat = await HostCommand.RunAsync(Stat, ["-c", "%b %B", "--", path], TimeSpan.FromSeconds(10), ct);
        var parts = stat.Stdout.Trim().Split(' ');
        if (stat.ExitCode != 0 || parts.Length != 2 || !long.TryParse(parts[0], out var blocks) || !long.TryParse(parts[1], out var unit))
            throw new IOException($"Could not read the allocated size of {path}.");
        return blocks * unit;
    }

    /// <summary>Removes every <c>*.partial</c> in a folder of the service's own (an unlink: a link is removed, never followed).</summary>
    private static void SweepPartials(string folder)
    {
        foreach (var partial in Directory.EnumerateFiles(folder, "*" + Partial)) DeleteQuietly(partial);
    }

    /// <summary>
    /// Copies <paramref name="source"/> to <paramref name="partial"/> (sparse, a reflink where the file system has them) and fsyncs it.
    /// Any failure, a cancellation included, removes <paramref name="partial"/> before it throws.
    /// </summary>
    private async Task CopyToPartialAsync(string source, string partial, CancellationToken ct)
    {
        File.Delete(partial);
        try
        {
            var run = await HostCommand.RunAsync(Cp, ["--reflink=auto", "--sparse=always", "--", source, partial], Timeout.InfiniteTimeSpan, ct);
            if (run.ExitCode != 0) throw new CopyFailedException(run.ExitCode);
            await delays.AtCopyStepAsync(CopyStep.Copied);
            await using (var file = new FileStream(partial, FileMode.Open, FileAccess.Write, FileShare.Read, 1))
                file.Flush(flushToDisk: true);
            await delays.AtCopyStepAsync(CopyStep.Synced);
        }
        catch
        {
            DeleteQuietly(partial);
            throw;
        }
    }

    /// <summary>
    /// Renames a whole, synced copy over <paramref name="target"/> (one <c>rename</c>: the target is the old file or the new one, never
    /// neither). From the rename's commit on nothing may fail this copy: a fault in a later step is logged, the folder sync is tried all
    /// the same, and no exception is thrown — the copy is in place, and reporting failure (or deleting the only other copy of the
    /// workspace) would be a lie. A rename that itself fails removes the copy and throws.
    /// </summary>
    private async Task RenameAsync(string partial, string target)
    {
        try
        {
            File.Move(partial, target, overwrite: true);
        }
        catch
        {
            DeleteQuietly(partial);
            throw;
        }
        // The rename committed: each later step is tried in its own no-fail block — a fault at one of them changes nothing
        // of the copy (it has its own name), and never skips the other.
        try
        {
            await delays.AtCopyStepAsync(CopyStep.Renamed);
        }
        catch (Exception e)
        {
            log.LogWarning("A fault after a copy's rename changed nothing of the copy: {ExceptionType}", e.GetType().Name);
        }
        try
        {
            MachineFolders.FsyncFolder(Path.GetDirectoryName(target)!);
            await delays.AtCopyStepAsync(CopyStep.Fsynced);
        }
        catch (Exception e)
        {
            log.LogWarning("Could not sync a workspace folder after a copy: {ExceptionType}", e.GetType().Name);
        }
    }

    /// <summary>
    /// Drops the undo points older than <paramref name="maxAgeMinutes"/>, then all but the newest <paramref name="keep"/> (by their
    /// files' times, then their names), never <paramref name="made"/>. Failures are logged: a prune that did not finish is done by the next.
    /// </summary>
    private async Task PruneAsync(MachineFolders folders, string made, int keep, int maxAgeMinutes)
    {
        var gate = Gate(folders.Id16);
        await gate.WaitAsync();
        try
        {
            var points = new DirectoryInfo(folders.Checkpoints).EnumerateFiles("*.img")
                .Where(f => CheckpointId.IsValid(Path.GetFileNameWithoutExtension(f.Name)))
                .OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name, StringComparer.Ordinal)
                .ToList();
            // File times are the system's clock, not the service's.
            var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(maxAgeMinutes);
            var drop = points.Where(f => f.LastWriteTimeUtc < cutoff).Concat(points.Skip(keep));
            foreach (var point in drop.DistinctBy(f => f.FullName))
                if (point.FullName != made) point.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Pruning undo points failed: {ExceptionType}", e.GetType().Name);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Whether the VM folder's file system has less than <see cref="FreeFloorGb"/> free (or cannot say how much).</summary>
    internal bool BelowFloor(out long free)
    {
        try
        {
            free = freeBytes(vmDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            free = 0;
        }
        return free < FreeFloorGb * GiB;
    }

    /// <summary>A folder of the service's own, 0700, unless it is there.</summary>
    private static void MakeFolder(string path)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("MicroVMs run on Linux only.");
        Directory.CreateDirectory(path, Mode0700);
    }

    private static void DeleteQuietly(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>A copy that <see cref="Cp"/> said failed, with its exit code (for the logs).</summary>
    private sealed class CopyFailedException(int exit) : IOException($"The copy exited {exit}.")
    {
        public int Exit { get; } = exit;
    }
}
