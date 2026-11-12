using System.Globalization;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// The flags every workspace container is created with, and the one check (<see cref="Matches"/>) that a container
/// found by name still carries all of them. No network, read-only root, every capability dropped, no new privileges,
/// user 10001:10001, an init process, exactly one mount (its own volume at /workspace), a size-limited /tmp, memory
/// without swap, a pids limit, a CPU limit where the engine can apply one, and an environment of exactly four variables.
/// </summary>
sealed class SealFlags(SandboxSettings settings, bool cpuLimit)
{
    public const string User = "10001:10001";
    /// <summary>
    /// SPIKE: a dev workspace's user: root inside the container. Rootless Podman maps container root to the unprivileged
    /// sandbox host user, so this is that user on the host, with only <see cref="DevCapabilities"/>.
    /// </summary>
    public const string DevUser = "0:0";
    /// <summary>SPIKE: what apt and dpkg need: own and chmod files, read past modes, drop to _apt, keep setgid bits.</summary>
    public static readonly IReadOnlyList<string> DevCapabilities = ["CHOWN", "DAC_OVERRIDE", "FOWNER", "FSETID", "SETUID", "SETGID"];

    /// <summary>SPIKE: who commands run as in this workspace.</summary>
    public string ExecUser(string key) => settings.IsDev(key) ? DevUser : User;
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
    /// <summary>The scratch profile's memory and CPU: what a checkpoint helper gets, for any workspace.</summary>
    public long MemoryBytes => settings.MemoryMb * MiB;
    public long NanoCpus => Nano(settings.Cpus);
    private long Nano(double cpus) => cpuLimit ? (long)Math.Round(cpus * 1_000_000_000) : 0;

    /// <summary>Exactly these four, nothing from the service. <paramref name="imagePath"/> is the image's own <c>PATH=</c> entry.</summary>
    public static IList<string> Environment(string imagePath) => ["HOME=" + WorkspacePath, imagePath, "LANG=C.UTF-8", "TZ=UTC"];

    /// <summary>
    /// SPIKE: a dev workspace's environment: the four, the proxy (every client the image has reads these), and where the
    /// owner opens its previews (the room id comes from the key).
    /// </summary>
    public static IList<string> DevEnvironment(string imagePath, string key)
    {
        var proxy = "http://" + DevNetwork.ProxyAlias + ":" + DevNetwork.ProxyPort;
        var room = Guid.ParseExact(key[2..], "N");
        return [.. Environment(imagePath),
            "HTTP_PROXY=" + proxy, "HTTPS_PROXY=" + proxy, "http_proxy=" + proxy, "https_proxy=" + proxy,
            "NO_PROXY=localhost,127.0.0.1", "no_proxy=localhost,127.0.0.1",
            "MESHSTEAD_PREVIEW=/preview/" + room.ToString("D") + "/"];
    }

    /// <summary>The variables the engine itself puts in every container (Podman: <c>container</c> and <c>HOSTNAME</c>).</summary>
    public static bool IsEngineVariable(string entry) =>
        entry.StartsWith("container=", StringComparison.Ordinal) || entry.StartsWith("HOSTNAME=", StringComparison.Ordinal);

    public CreateContainerParameters For(string key, string imagePath)
    {
        var p = settings.ProfileFor(key);
        var network = p.Dev ? DevNetwork.NetworkName(settings.Prefix, key) : "none";
        var parameters = Create(key, imagePath, p, network);
        if (p.Dev)
            parameters.NetworkingConfig = new NetworkingConfig
            {
                EndpointsConfig = new Dictionary<string, EndpointSettings> { [network] = new EndpointSettings() },
            };
        return parameters;
    }

    private CreateContainerParameters Create(string key, string imagePath, WorkspaceProfile p, string network) => new()
    {
        Name = SandboxNames.Container(settings.Prefix, key),
        Image = p.Image,
        User = p.Dev ? DevUser : User,
        Cmd = [.. Command],
        WorkingDir = WorkspacePath,
        Env = p.Dev ? DevEnvironment(imagePath, key) : Environment(imagePath),
        Labels = new Dictionary<string, string>
        {
            [OwnerLabel] = settings.Prefix,
            [RoleLabel] = WorkspaceRole,
            [WorkspaceLabel] = key,
        },
        HostConfig = new HostConfig
        {
            NetworkMode = network,
            Privileged = false,
            // SPIKE: a dev workspace's root filesystem is writable (apt), and lost when the container is replaced.
            ReadonlyRootfs = !p.Dev,
            CapDrop = ["ALL"],
            CapAdd = p.Dev ? [.. DevCapabilities] : [],
            SecurityOpt = ["no-new-privileges"],
            Init = true,
            Mounts =
            [
                new Mount { Type = "volume", Source = SandboxNames.WorkspaceVolume(settings.Prefix, key), Target = WorkspacePath, ReadOnly = false },
            ],
            Tmpfs = new Dictionary<string, string> { ["/tmp"] = "size=" + (p.TmpfsMb * MiB).ToString(CultureInfo.InvariantCulture) },
            Memory = p.MemoryMb * MiB,
            MemorySwap = p.MemoryMb * MiB,
            PidsLimit = p.PidsLimit,
            NanoCPUs = Nano(p.Cpus),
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
        var p = settings.ProfileFor(key);
        var memory = p.MemoryMb * MiB;

        if (inspect.Name?.TrimStart('/') != SandboxNames.Container(settings.Prefix, key)) return "name";
        if (config.Image != p.Image) return "image";
        if (!Label(config, OwnerLabel, settings.Prefix) || !Label(config, RoleLabel, WorkspaceRole) || !Label(config, WorkspaceLabel, key))
            return "labels";

        if (!p.Dev && host.NetworkMode != "none") return "network";
        if (p.Dev)
        {
            // SPIKE: exactly one network, the workspace's own internal one (whose only other member is the egress proxy).
            var net = DevNetwork.NetworkName(settings.Prefix, key);
            var nets = inspect.NetworkSettings?.Networks;
            if (nets is not { Count: 1 } || !nets.ContainsKey(net)) return "network";
        }
        if (host.Privileged) return "privileged";
        if (!p.Dev && !host.ReadonlyRootfs) return "read-only root";
        if (p.Dev && host.ReadonlyRootfs) return "writable root";
        var added = (host.CapAdd ?? []).Select(c => c.StartsWith("CAP_", StringComparison.Ordinal) ? c[4..] : c).ToHashSet(StringComparer.Ordinal);
        if (!p.Dev && added.Count > 0) return "capabilities added";
        // SPIKE: Podman reports caps relative to its default set: a dev container's six are all in it, so they show as
        // not dropped (and not added). What must hold: nothing outside the six is added, and every other default is dropped.
        if (p.Dev && !added.IsSubsetOf(DevCapabilities)) return "capabilities added";
        var dropped = (host.CapDrop ?? []).Select(c => c.StartsWith("CAP_", StringComparison.Ordinal) ? c[4..] : c).ToHashSet(StringComparer.Ordinal);
        var mustDrop = p.Dev ? PodmanDefaultCapabilities.Except(DevCapabilities) : PodmanDefaultCapabilities;
        if (!dropped.Contains("ALL") && !mustDrop.All(dropped.Contains)) return "capabilities dropped";
        var securityOpt = host.SecurityOpt ?? [];
        if (!securityOpt.Any(o => o is "no-new-privileges" or "no-new-privileges:true" or "no-new-privileges=true")) return "no-new-privileges";
        if (securityOpt.Any(o => o.Contains("unconfined", StringComparison.Ordinal) || o == "label=disable")) return "security options";
        if (config.User != (p.Dev ? DevUser : User)) return "user";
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
            || !tmp.Split(',').Contains("size=" + (p.TmpfsMb * MiB).ToString(CultureInfo.InvariantCulture)))
            return "tmpfs";
        if (host.Memory != memory) return "memory";
        if (host.MemorySwap != memory) return "swap";
        if (host.PidsLimit != p.PidsLimit) return "pids";
        if (host.NanoCPUs != Nano(p.Cpus)) return "cpus";

        var env = (config.Env ?? []).Where(e => !IsEngineVariable(e)).ToList();
        if (p.Dev)
        {
            var path = env.FirstOrDefault(e => e.StartsWith("PATH=", StringComparison.Ordinal));
            var expected = path is null ? null : DevEnvironment(path, key);
            return expected is not null && env.Count == expected.Count && expected.All(env.Contains) ? null : "environment";
        }
        if (env.Count != 4 || !env.Contains("HOME=" + WorkspacePath) || !env.Contains("LANG=C.UTF-8") || !env.Contains("TZ=UTC")
            || env.Count(e => e.StartsWith("PATH=", StringComparison.Ordinal)) != 1)
            return "environment";
        return null;
    }

    private static bool Label(ContainerConfig config, string name, string value) =>
        config.Labels is not null && config.Labels.TryGetValue(name, out var actual) && actual == value;

    private static bool IsHost(string? mode) => string.Equals(mode, "host", StringComparison.Ordinal);
}
