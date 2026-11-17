using System.Globalization;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// The flags every workspace container is created with, and the one check (<see cref="Matches"/>) that a container
/// found by name still carries all of them. No network, read-only root, every capability dropped, no new privileges,
/// the pinned seccomp profile (<see cref="ProfileFile"/>, compared by its whole host path), user 10001:10001, an init
/// process, exactly one mount (its own volume at /workspace), a size-limited /tmp, memory without swap, a pids limit, a
/// CPU limit where the engine can apply one, and an environment of exactly four variables.
/// </summary>
sealed class SealFlags(SandboxSettings settings, bool cpuLimit, ProfileFile profile)
{
    public const string User = "10001:10001";
    public const string WorkspacePath = "/workspace";
    public const string OwnerLabel = "meshstead.sandbox.owner";
    public const string RoleLabel = "meshstead.role";
    public const string WorkspaceLabel = "meshstead.workspace";
    public const string WorkspaceRole = "workspace";

    /// <summary>Not <c>sleep</c>, so a test that looks for a leftover <c>sleep</c> cannot find the container's own.</summary>
    public static readonly IReadOnlyList<string> Command = ["tail", "-f", "/dev/null"];

    /// <summary>Podman's inspect reports a drop of <c>ALL</c> as each capability of its default set, by name.</summary>
    public static readonly IReadOnlySet<string> PodmanDefaultCapabilities = new HashSet<string>(StringComparer.Ordinal)
    {
        "CHOWN", "DAC_OVERRIDE", "FOWNER", "FSETID", "KILL", "NET_BIND_SERVICE", "SETFCAP", "SETGID", "SETPCAP", "SETUID", "SYS_CHROOT",
    };

    private const long MiB = 1024 * 1024;

    public bool CpuLimit => cpuLimit;
    /// <summary>The seccomp profile every container is created under, and the one way to create one.</summary>
    public ProfileFile Profile => profile;
    /// <summary>The one list of security options, for workspace containers and helpers alike.</summary>
    public IList<string> SecurityOptions => ["no-new-privileges", profile.SecurityOption];
    public long MemoryBytes => settings.MemoryMb * MiB;
    private long TmpfsBytes => settings.TmpfsMb * MiB;
    public long NanoCpus => cpuLimit ? (long)Math.Round(settings.Cpus * 1_000_000_000) : 0;

    /// <summary>Exactly these four, nothing from the service. <paramref name="imagePath"/> is the image's own <c>PATH=</c> entry.</summary>
    public static IList<string> Environment(string imagePath) => ["HOME=" + WorkspacePath, imagePath, "LANG=C.UTF-8", "TZ=UTC"];

    /// <summary>The variables the engine itself puts in every container (Podman: <c>container</c> and <c>HOSTNAME</c>).</summary>
    public static bool IsEngineVariable(string entry) =>
        entry.StartsWith("container=", StringComparison.Ordinal) || entry.StartsWith("HOSTNAME=", StringComparison.Ordinal);

    public CreateContainerParameters For(string key, string imagePath) => new()
    {
        Name = SandboxNames.Container(settings.Prefix, key),
        Image = settings.Image,
        User = User,
        Cmd = [.. Command],
        WorkingDir = WorkspacePath,
        Env = Environment(imagePath),
        Labels = new Dictionary<string, string>
        {
            [OwnerLabel] = settings.Prefix,
            [RoleLabel] = WorkspaceRole,
            [WorkspaceLabel] = key,
        },
        HostConfig = new HostConfig
        {
            NetworkMode = "none",
            Privileged = false,
            ReadonlyRootfs = true,
            CapDrop = ["ALL"],
            SecurityOpt = [.. SecurityOptions],
            Init = true,
            Mounts =
            [
                new Mount { Type = "volume", Source = SandboxNames.WorkspaceVolume(settings.Prefix, key), Target = WorkspacePath, ReadOnly = false },
            ],
            Tmpfs = new Dictionary<string, string> { ["/tmp"] = "size=" + TmpfsBytes.ToString(CultureInfo.InvariantCulture) },
            Memory = MemoryBytes,
            MemorySwap = MemoryBytes,
            PidsLimit = settings.PidsLimit,
            NanoCPUs = NanoCpus,
        },
    };

    /// <summary>True only when the inspected container is this workspace's and carries every flag above.</summary>
    public bool Matches(ContainerInspectResponse inspect, string key) => Difference(inspect, key) is null;

    /// <summary>The first flag the container differs in, by name (never a value), or null when it matches.</summary>
    public string? Difference(ContainerInspectResponse inspect, string key)
    {
        var config = inspect.Config;
        var host = inspect.HostConfig;
        if (config is null || host is null) return "configuration";
        var volume = SandboxNames.WorkspaceVolume(settings.Prefix, key);

        if (inspect.Name?.TrimStart('/') != SandboxNames.Container(settings.Prefix, key)) return "name";
        if (config.Image != settings.Image) return "image";
        if (!Label(config, OwnerLabel, settings.Prefix) || !Label(config, RoleLabel, WorkspaceRole) || !Label(config, WorkspaceLabel, key))
            return "labels";

        if (host.NetworkMode != "none") return "network";
        if (host.Privileged) return "privileged";
        if (!host.ReadonlyRootfs) return "read-only root";
        if (host.CapAdd is { Count: > 0 }) return "capabilities added";
        var dropped = (host.CapDrop ?? []).Select(c => c.StartsWith("CAP_", StringComparison.Ordinal) ? c[4..] : c).ToHashSet(StringComparer.Ordinal);
        if (!dropped.Contains("ALL") && !PodmanDefaultCapabilities.All(dropped.Contains)) return "capabilities dropped";
        var securityOpt = host.SecurityOpt ?? [];
        if (!securityOpt.Any(o => o is "no-new-privileges" or "no-new-privileges:true" or "no-new-privileges=true")) return "no-new-privileges";
        if (!profile.IsTheOnlyProfileIn(securityOpt)) return "seccomp profile";
        // The profile's own entry is left out: its folder's path may hold any text, "unconfined" included.
        if (securityOpt.Any(o => o != profile.SecurityOption && (o.Contains("unconfined", StringComparison.Ordinal) || o == "label=disable")))
            return "security options";
        if (config.User != User) return "user";
        if (host.Init != true) return "init";
        if (!(config.Cmd ?? []).SequenceEqual(Command)) return "command";
        if (config.Entrypoint is { Count: > 0 } entrypoint && !(entrypoint.Count == 1 && entrypoint[0].Length == 0)) return "entrypoint";
        if (config.WorkingDir != WorkspacePath) return "working directory";
        if (IsHost(host.PidMode) || IsHost(host.IpcMode) || IsHost(host.UsernsMode) || IsHost(host.UTSMode) || IsHost(host.CgroupnsMode))
            return "namespaces";

        // Exactly one mount: the workspace's own volume, read-write at /workspace.
        if (inspect.Mounts is not { Count: 1 } mounts) return "mounts";
        var mount = mounts[0];
        if (mount.Type != "volume" || mount.Name != volume || mount.Destination != WorkspacePath || !mount.RW) return "mounts";
        if ((host.Binds ?? []).Any(b => b != $"{volume}:{WorkspacePath}" && !b.StartsWith($"{volume}:{WorkspacePath}:", StringComparison.Ordinal)))
            return "binds";
        if ((host.Mounts ?? []).Any(m => m.Type != "volume" || m.Source != volume || m.Target != WorkspacePath || m.ReadOnly == true))
            return "mounts";
        if (host.VolumesFrom is { Count: > 0 }) return "volumes from";
        if (host.Devices is { Count: > 0 }) return "devices";

        if (host.Tmpfs is not { Count: 1 } tmpfs || !tmpfs.TryGetValue("/tmp", out var tmp)
            || !tmp.Split(',').Contains("size=" + TmpfsBytes.ToString(CultureInfo.InvariantCulture)))
            return "tmpfs";
        if (host.Memory != MemoryBytes) return "memory";
        if (host.MemorySwap != MemoryBytes) return "swap";
        if (host.PidsLimit != settings.PidsLimit) return "pids";
        if (host.NanoCPUs != NanoCpus) return "cpus";

        var env = (config.Env ?? []).Where(e => !IsEngineVariable(e)).ToList();
        if (env.Count != 4 || !env.Contains("HOME=" + WorkspacePath) || !env.Contains("LANG=C.UTF-8") || !env.Contains("TZ=UTC")
            || env.Count(e => e.StartsWith("PATH=", StringComparison.Ordinal)) != 1)
            return "environment";
        return null;
    }

    private static bool Label(ContainerConfig config, string name, string value) =>
        config.Labels is not null && config.Labels.TryGetValue(name, out var actual) && actual == value;

    private static bool IsHost(string? mode) => string.Equals(mode, "host", StringComparison.Ordinal);
}
