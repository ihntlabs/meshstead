using Meshstead.Sandbox.Abstractions;

namespace Meshstead.Sandbox.Containers;

/// <summary>What the container backend's start checks found: whether the CPU limit is enforced, the warnings for <c>/status</c>, and the profile written.</summary>
sealed record ContainersCheck(bool CpuLimit, IReadOnlyList<string> Warnings, ProfileFile Profile);

/// <summary>
/// The container backend's start checks: the engine must be rootless Podman that can apply the memory and pids limits (a CPU limit
/// it cannot apply is a warning), and the seccomp profile must be written into the folder the service shares with Podman. Each
/// failure throws with a message that names the fix, which stops the host.
/// </summary>
sealed class ContainersDoctor(IEngineInfo engine, SandboxSettings settings, ILogger log)
{
    public const string Unreachable =
        "The container engine at Sandbox:Endpoint can't be reached. The sandbox needs rootless Podman's API socket: as the sandbox user, run systemctl --user enable --now podman.socket, and set Sandbox:Endpoint to that socket (unix:///run/user/<uid>/podman/podman.sock).";
    public const string NotPodman =
        "The engine at Sandbox:Endpoint is not Podman. The sandbox runs only on rootless Podman: install it (Debian/Ubuntu: sudo apt install podman uidmap passt), run systemctl --user enable --now podman.socket as the sandbox user, and set Sandbox:Endpoint to that socket.";
    public const string NotRootless =
        "Podman at Sandbox:Endpoint runs as root. The sandbox runs only on rootless Podman: set Sandbox:Endpoint to the sandbox user's own socket (as that user: systemctl --user enable --now podman.socket; unix:///run/user/<uid>/podman/podman.sock).";
    public const string NoLimits =
        "Rootless Podman can't apply the sandbox's memory and pids limits: the cgroup controllers are not delegated to the sandbox user. Delegate them (a systemd drop-in for user@.service with Delegate=memory pids cpu), then log the sandbox user in again.";
    public const string CpuNotEnforced = "The CPU limit is not enforced: the cpu controller is not delegated to the sandbox user.";
    public const string NoSharedDirectory = "Sandbox:SharedDirectory is required when Sandbox:Endpoint is not a unix socket.";

    public static string HostDirectoryNotFull(string value) =>
        $"Sandbox:SharedDirectoryOnHost must be a full path (it starts with /), not {value}.";

    public static string ProfileNotWritable(string folder) =>
        $"The sandbox can't write its seccomp profile into {folder}. Sandbox:SharedDirectory must be a folder the service can write; under Docker Compose it is the Podman socket's folder, mounted read-write at /run/podman.";

    /// <summary>The checks, in order: the engine, then the profile. Each failure throws.</summary>
    public async Task<ContainersCheck> CheckAsync(CancellationToken ct)
    {
        EngineInfo info;
        try
        {
            info = await engine.GetAsync(ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException(Unreachable, e);
        }
        if (!info.IsPodman) throw new InvalidOperationException(NotPodman);
        if (!info.Rootless) throw new InvalidOperationException(NotRootless);
        if (!info.MemoryLimit || !info.PidsLimit) throw new InvalidOperationException(NoLimits);
        IReadOnlyList<string> warnings = [];
        if (!info.CpuLimit)
        {
            warnings = [CpuNotEnforced];
            log.LogWarning(CpuNotEnforced);
        }
        return new ContainersCheck(info.CpuLimit, warnings, WriteProfile());
    }

    /// <summary>
    /// Writes the seccomp profile into the folder the service shares with Podman, and returns where it is on both sides.
    /// Each failure throws with a message that names the setting.
    /// </summary>
    private ProfileFile WriteProfile()
    {
        string directory;
        if (!string.IsNullOrEmpty(settings.SharedDirectory))
            directory = Path.GetFullPath(settings.SharedDirectory);
        else if (Uri.TryCreate(settings.Endpoint, UriKind.Absolute, out var endpoint) && endpoint.Scheme == "unix"
                 && Path.GetDirectoryName(endpoint.LocalPath) is { Length: > 0 } socketFolder)
            directory = socketFolder;
        else
            throw new InvalidOperationException(NoSharedDirectory);

        var onHost = settings.SharedDirectoryOnHost;
        if (string.IsNullOrEmpty(onHost)) onHost = directory;
        else if (!Path.IsPathFullyQualified(onHost)) throw new InvalidOperationException(HostDirectoryNotFull(onHost));

        var profile = new ProfileFile(SeccompProfile.Embedded, directory, onHost, log);
        try
        {
            profile.Write();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(ProfileNotWritable(directory), e);
        }
        log.LogInformation("Seccomp profile written to {LocalPath}; Podman is given {HostPath}", profile.LocalPath, profile.HostPath);
        return profile;
    }
}
