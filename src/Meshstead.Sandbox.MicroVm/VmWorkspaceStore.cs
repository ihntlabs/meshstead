using System.Collections.Concurrent;
using Meshstead.GuestProtocol;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>
/// The microVMs' workspaces: each key's files are its own sparse ext4 image, <c>&lt;vm&gt;/k/&lt;id16&gt;/disks/workspace.img</c>, with the
/// key stored beside it in <c>host/key</c> (the folder's name is a hash, so the stored key is what says whose it is, and it is compared
/// on every open). A workspace's lifetime is not its machine's: <see cref="DeleteAsync"/> is the only thing that removes the image,
/// the key or <c>host/checkpoints/</c>; removing a machine removes its layer and its record only. The host never mounts, checks or
/// reads an image a guest has written.
/// <para>
/// No undo points yet (the plan's T10): a snapshot fails (so a turn's checkpoint is <c>Failed</c> and its command still runs), a
/// restore finds nothing, and nothing in <c>host/checkpoints/</c> is touched but by <see cref="DeleteAsync"/>.
/// </para>
/// </summary>
internal sealed class VmWorkspaceStore(SandboxSettings settings, string vmDirectory) : IWorkspaceStore
{
    public const string DiskMissing = "This workspace's disk is missing; restore an undo point or delete the workspace.";

    /// <summary>Making a key's workspace, one at a time per key (the host's checkpoint path makes it outside the key's lock).</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    private MachineFolders For(string key) => MachineFolders.For(vmDirectory, settings.Prefix, key);

    private SemaphoreSlim Gate(string id16) => _gates.GetOrAdd(id16, _ => new SemaphoreSlim(1, 1));

    /// <summary>Every key with a workspace folder of this install's (its stored key hashes to the folder's name under this prefix).</summary>
    public Task<IReadOnlyList<string>> KeysAsync(CancellationToken ct)
    {
        var keys = new List<string>();
        var k = Path.Combine(vmDirectory, "k");
        if (!Directory.Exists(k)) return Task.FromResult<IReadOnlyList<string>>(keys);
        foreach (var folder in Directory.EnumerateDirectories(k))
        {
            var name = Path.GetFileName(folder);
            if (!MachineFolders.IsId16(name)) continue;
            if (OwnKey(MachineFolders.ForId(vmDirectory, name)) is { } key) keys.Add(key);
        }
        return Task.FromResult<IReadOnlyList<string>>(keys);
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
    /// The key's folders, its stored key and its workspace image, each made unless it is there. A fresh image is made only for a key with
    /// no workspace state at all: an image missing beside undo points is <see cref="DiskMissing"/>, never an empty disk.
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
            if (File.Exists(folders.WorkspaceImage)) return;
            if (Directory.Exists(folders.Checkpoints) && Directory.EnumerateFileSystemEntries(folders.Checkpoints).Any())
                throw new InvalidOperationException(DiskMissing);
            await MachineFolders.CreateSparseExt4(folders.WorkspaceImage, settings.WorkspaceDiskGb, GuestUsers.Agent, ct);
        }
        finally
        {
            gate.Release();
        }
    }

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
            File.Delete(folders.WorkspaceImage + ".partial");
            File.Delete(folders.WorkspaceImage);
            File.Delete(folders.BootSecretImage);
            File.Delete(folders.CompromisedFile + ".partial");
            File.Delete(folders.CompromisedFile);
            // The socket folder's own entries (the VMM's stale socket, the closed network socket): unlinked, never followed.
            if (Directory.Exists(folders.Sock))
                foreach (var entry in Directory.EnumerateFileSystemEntries(folders.Sock))
                    if (new FileInfo(entry).LinkTarget is not null || !Directory.Exists(entry)) File.Delete(entry);
            File.Delete(folders.KeyFile + ".partial");
            File.Delete(folders.KeyFile);
            foreach (var folder in new[] { folders.Sock, folders.Disks, folders.Host, folders.Root })
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>No undo points yet: a snapshot fails, and nothing is made.</summary>
    public Task<SnapshotResult> SnapshotAsync(string key, string name, bool replace, int keep, int maxAgeMinutes, TimeSpan limit, CancellationToken ct) =>
        Task.FromResult(new SnapshotResult(SnapshotOutcome.Failed, null));

    /// <summary>No undo points yet: there is none to put back, and the workspace is not touched.</summary>
    public Task<RestoreResult> RestoreAsync(string key, string id, TimeSpan limit) => Task.FromResult(new RestoreResult(RestoreOutcome.NotThere, 0));

    public Task<bool> HasAsync(string key, string id, TimeSpan limit, CancellationToken ct) => Task.FromResult(false);

    public Task<bool> HasStorageAsync(string key, CancellationToken ct) => ExistsAsync(key, ct);

    /// <summary>No undo points yet: none of the names is there.</summary>
    public Task<int> DeleteCheckpointsAsync(string key, IReadOnlyList<string> names, TimeSpan limit, CancellationToken ct) => Task.FromResult(0);
}
