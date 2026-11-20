using System.Globalization;
using System.Net;
using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Containers;

/// <summary>
/// The workspaces on rootless Podman: each key's files are its volume (<see cref="SandboxNames.WorkspaceVolume"/>), and its undo points
/// are <c>/checkpoints/&lt;id&gt;.tar.gz</c> in its own checkpoint volume (<see cref="SandboxNames.CheckpointVolume"/>), which only a helper
/// container (<see cref="HelperFlags"/>) ever mounts: nothing an agent runs can read, change or delete one. A whole copy made with
/// <c>tar</c>, not a shadow git store, because a workspace may hold git repositories of its own, which such a store would record as
/// links, not contents. Every file operation here is a helper's fixed command; the sandbox service opens no workspace file itself.
/// Nothing a command carries or prints is logged: the workspace key and exit codes only.
/// </summary>
internal sealed class ContainerWorkspaceStore(IDockerClient docker, SandboxSettings settings, HelperFlags helper, TimeProvider time, ILogger log)
    : IWorkspaceStore
{
    /// <summary>The bound of clearing a snapshot's partial file.</summary>
    private static readonly TimeSpan PartialClearTimeout = TimeSpan.FromSeconds(10);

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

    /// <summary>The scratch and other workspace keys of the volumes this prefix owns (a volume's workspace label names its key), each once.</summary>
    public async Task<IReadOnlyList<string>> KeysAsync(CancellationToken ct)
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
                && v.Labels.ContainsKey(SealFlags.WorkspaceLabel))
            .Select(v => v.Labels[SealFlags.WorkspaceLabel])
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Whether the key's workspace volume is there.</summary>
    public Task<bool> ExistsAsync(string key, CancellationToken ct) => VolumeExistsAsync(SandboxNames.WorkspaceVolume(settings.Prefix, key), ct);

    /// <summary>
    /// Both volumes, labelled as the workspace's, so a helper's mount never makes one unlabelled. A brand-new workspace
    /// volume may be mounted first by the helper: Podman (4.9 and 5.7) still gives it the image's ownership of
    /// /workspace, which <c>a_brand_new_workspace_first_seen_by_a_helper_stays_the_sandbox_users</c> checks.
    /// </summary>
    public async Task EnsureAsync(string key, CancellationToken ct)
    {
        await EnsureVolumeAsync(SandboxNames.WorkspaceVolume(settings.Prefix, key), key, ct);
        await EnsureVolumeAsync(SandboxNames.CheckpointVolume(settings.Prefix, key), key, ct);
    }

    /// <summary>Removes the workspace's two volumes, its files' and its undo points', in that order.</summary>
    public async Task DeleteAsync(string key, CancellationToken ct)
    {
        await RemoveVolumeAsync(SandboxNames.WorkspaceVolume(settings.Prefix, key), ct);
        await RemoveVolumeAsync(SandboxNames.CheckpointVolume(settings.Prefix, key), ct);
    }

    /// <summary>The snapshot script in a helper; one that runs out of <paramref name="limit"/> has its partial file cleared.</summary>
    public async Task<SnapshotResult> SnapshotAsync(string key, string name, bool replace, int keep, int maxAgeMinutes, TimeSpan limit, CancellationToken ct)
    {
        var minutes = maxAgeMinutes.ToString(CultureInfo.InvariantCulture);
        try
        {
            var exit = await RunHelperAsync(key, HelperAccess.Snapshot,
                ["sh", "-c", SnapshotScript, "sh", name, replace ? "replace" : "new", keep.ToString(CultureInfo.InvariantCulture), minutes], limit, ct);
            return exit switch
            {
                0 => new SnapshotResult(SnapshotOutcome.Made, 0),
                AlreadyThere => new SnapshotResult(SnapshotOutcome.AlreadyThere, AlreadyThere),
                _ => new SnapshotResult(SnapshotOutcome.Failed, exit),
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try
            {
                await RunHelperAsync(key, HelperAccess.Snapshot, ["rm", "-f", "--", $"{HelperFlags.CheckpointsPath}/{name}.tar.gz.partial"],
                    PartialClearTimeout, CancellationToken.None);
            }
            catch (Exception e)
            {
                log.LogWarning("Checkpoint in {Workspace}: could not clear a partial snapshot: {ExceptionType}", key, e.GetType().Name);
            }
            return new SnapshotResult(SnapshotOutcome.TimedOut, null);
        }
    }

    /// <summary>The restore script in a helper that mounts the workspace writable and the checkpoint volume read-only.</summary>
    public async Task<RestoreResult> RestoreAsync(string key, string id, TimeSpan limit)
    {
        var exit = await RunHelperAsync(key, HelperAccess.Restore, ["sh", "-c", RestoreScript, "sh", id], limit, CancellationToken.None);
        return exit switch
        {
            0 => new RestoreResult(RestoreOutcome.Restored, 0),
            NotThere => new RestoreResult(RestoreOutcome.NotThere, NotThere),
            _ => new RestoreResult(RestoreOutcome.HalfRestored, exit),
        };
    }

    /// <summary>The checkpoint volume first (nothing is made for a key without one), then a look helper's <c>test -f</c>.</summary>
    public async Task<bool> HasAsync(string key, string id, TimeSpan limit, CancellationToken ct)
    {
        if (!await VolumeExistsAsync(SandboxNames.CheckpointVolume(settings.Prefix, key), ct)) return false;
        return PresenceOf(await RunHelperAsync(key, HelperAccess.Look, ["test", "-f", $"{HelperFlags.CheckpointsPath}/{id}.tar.gz"], limit, ct));
    }

    /// <summary>Both volumes, the checkpoint volume's first: a helper mounts both (the workspace's read-only), and with either missing would make it.</summary>
    public async Task<bool> HasStorageAsync(string key, CancellationToken ct) =>
        await VolumeExistsAsync(SandboxNames.CheckpointVolume(settings.Prefix, key), ct)
        && await VolumeExistsAsync(SandboxNames.WorkspaceVolume(settings.Prefix, key), ct);

    /// <summary>The archives, each name once, removed by a snapshot helper's <c>rm -f</c>: its exit code.</summary>
    public Task<int> DeleteCheckpointsAsync(string key, IReadOnlyList<string> names, TimeSpan limit, CancellationToken ct) =>
        RunHelperAsync(key, HelperAccess.Snapshot, ["rm", "-f", "--", .. names.Distinct().Select(n => $"{HelperFlags.CheckpointsPath}/{n}.tar.gz")], limit, ct);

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

    /// <summary>Runs one helper to its end and returns its exit code. The helper is removed whatever happens.</summary>
    private async Task<int> RunHelperAsync(string workspace, HelperAccess access, IReadOnlyList<string> argv, TimeSpan limit, CancellationToken ct)
    {
        using var bound = new CancellationTokenSource(limit, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);
        var creating = HelperContainers.CreateAsync(helper, docker, workspace, access, argv, linked.Token, out var name);
        string id;
        try
        {
            id = (await creating).ID;
        }
        catch (OperationCanceledException)
        {
            // The engine may have made it without answering.
            await RemoveHelperAsync(name, workspace);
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
            if (!await PodmanBackend.RemoveContainerAsync(docker, time, log, idOrName)) log.LogWarning("A checkpoint helper for {Workspace} was not removed", workspace);
        }
        catch (Exception e)
        {
            log.LogWarning("A checkpoint helper for {Workspace} was not removed: {ExceptionType}", workspace, e.GetType().Name);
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
}
