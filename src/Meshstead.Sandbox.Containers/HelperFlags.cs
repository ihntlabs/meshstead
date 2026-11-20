using Docker.DotNet.Models;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Containers;

/// <summary>What a checkpoint helper may touch: the checkpoint volume alone, or with the workspace read-only or writable.</summary>
enum HelperAccess
{
    /// <summary>The checkpoint volume, read-only; no workspace.</summary>
    Look,
    /// <summary>The workspace read-only, the checkpoint volume writable.</summary>
    Snapshot,
    /// <summary>
    /// The workspace writable, the checkpoint volume read-only. The plan said both writable; this departs from it on
    /// purpose (defence in depth): unpacking only reads the archive, and the "before undo" copy is a Snapshot helper of
    /// its own, so a restore's helper never needs to write a checkpoint.
    /// </summary>
    Restore,
}

/// <summary>
/// The flags of a checkpoint helper: the one other kind of container the sandbox starts, short-lived, from the same
/// image as the workspace's. No network, not privileged, read-only root, no new privileges, under the same seccomp
/// profile as the workspace containers, the workspace container's CPU limit and its own memory and pids limits
/// (<see cref="MemoryMb"/>, <see cref="PidsLimit"/>), whatever a workspace's are raised to. It runs as <c>0:0</c>,
/// which is root only inside the rootless user namespace (on the host, the unprivileged sandbox user), with every
/// capability dropped but the four it needs to read and put back files the sandbox user made unreadable, and to own a
/// new checkpoint volume. Its mounts are the workspace's volume at
/// <c>/workspace</c> and the workspace's checkpoint volume at <c>/checkpoints</c> (writable only for a snapshot), and
/// nothing else: never a network socket's folder, whatever the workspace's profile, and no proxy variable. Its command is fixed
/// text from <see cref="Checkpoints"/>, with the checkpoint id as its own argument.
/// </summary>
sealed class HelperFlags(SandboxSettings settings, SealFlags seal)
{
    public const string User = "0:0";
    public const string HelperRole = "helper";
    public const string CheckpointsPath = "/checkpoints";

    /// <summary>Read past any mode, search any folder, set modes and times on files it does not own, put back their owners.</summary>
    public static readonly IReadOnlyList<string> Capabilities = ["CHOWN", "DAC_OVERRIDE", "DAC_READ_SEARCH", "FOWNER"];

    /// <summary>A helper's memory, without swap, in MiB: its own, not a workspace's.</summary>
    public const int MemoryMb = 1024;
    /// <summary>A helper's pids limit: its own, not a workspace's.</summary>
    public const int PidsLimit = 256;

    /// <summary>The seal's profile: helpers are created through it, as workspace containers are.</summary>
    public ProfileFile Profile => seal.Profile;

    /// <summary>Exactly these, for every helper, whatever the workspace's profile: <c>no-new-privileges</c> and the seccomp profile.</summary>
    public IList<string> SecurityOptions => ["no-new-privileges", seal.Profile.SecurityOption];

    public CreateContainerParameters For(string key, HelperAccess access, IReadOnlyList<string> argv)
    {
        List<Mount> mounts =
        [
            new Mount
            {
                Type = "volume",
                Source = SandboxNames.CheckpointVolume(settings.Prefix, key),
                Target = CheckpointsPath,
                ReadOnly = access != HelperAccess.Snapshot,
            },
        ];
        if (access != HelperAccess.Look)
            mounts.Insert(0, new Mount
            {
                Type = "volume",
                Source = SandboxNames.WorkspaceVolume(settings.Prefix, key),
                Target = SealFlags.WorkspacePath,
                ReadOnly = access == HelperAccess.Snapshot,
            });

        return new CreateContainerParameters
        {
            // Its own namespace beside the workspace containers' (a key starts "p-" or "r-"), unique per helper.
            Name = $"{settings.Prefix}-helper-{key}-{Guid.NewGuid():N}",
            Image = settings.Image,
            User = User,
            Cmd = [.. argv],
            WorkingDir = "/",
            // Its command is PID 1 with no init, which ignores TERM: removing a helper mid-snapshot would otherwise wait
            // out the engine's 10 s stop timeout. A helper has nothing to flush; a cut-off partial file is cleared after.
            StopSignal = "SIGKILL",
            Labels = new Dictionary<string, string>
            {
                [SealFlags.OwnerLabel] = settings.Prefix,
                [SealFlags.RoleLabel] = HelperRole,
                [SealFlags.WorkspaceLabel] = key,
            },
            HostConfig = new HostConfig
            {
                NetworkMode = "none",
                Privileged = false,
                ReadonlyRootfs = true,
                CapDrop = ["ALL"],
                CapAdd = [.. Capabilities],
                SecurityOpt = SecurityOptions,
                Mounts = mounts,
                Memory = MemoryMb * 1024L * 1024,
                MemorySwap = MemoryMb * 1024L * 1024,
                PidsLimit = PidsLimit,
                NanoCPUs = seal.NanoCpus,
            },
        };
    }
}
