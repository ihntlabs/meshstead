using Docker.DotNet;
using Docker.DotNet.Models;

namespace Meshstead.Sandbox;

/// <summary>
/// The profile as Podman reads it: written by this service into a folder it shares with Podman, named by its hash.
/// <paramref name="directory"/> is that folder as the service sees it, <paramref name="directoryOnHost"/> the same folder
/// as Podman sees it (they differ when the service runs in a container). Every container the sandbox starts is created
/// through <see cref="CreateContainerAsync"/>, and every seal checks <see cref="IsTheOnlyProfileIn"/>.
/// </summary>
sealed class ProfileFile(SeccompProfile profile, string directory, string directoryOnHost, ILogger log)
{
    /// <summary>The engine's text when it cannot open the profile: <c>container create: opening seccomp profile failed: open …</c>.</summary>
    private const string EngineRefusal = "seccomp profile";

    public string LocalPath { get; } = Path.Join(directory, profile.FileName);
    public string HostPath { get; } = Path.Join(directoryOnHost, profile.FileName);
    public string SecurityOption => "seccomp=" + HostPath;

    public static string ProfileNotReadable(string hostPath) =>
        $"Podman can't open the seccomp profile at {hostPath}: the path is wrong, or Podman's user can't read the file. Sandbox:SharedDirectoryOnHost must be the folder Sandbox:SharedDirectory as Podman sees it, and the file is readable only by the user the service runs as; under Docker Compose both folders come from MESHSTEAD_PODMAN_DIR and the service runs as the socket's owner.";

    public static string ProfileNotRewritten(string folder, string hostPath) =>
        $"The seccomp profile at {hostPath} was missing, and the sandbox can't write it again into {folder}. Sandbox:SharedDirectory must be a folder the service can write; under Docker Compose it is the Podman socket's folder, mounted read-write at /run/podman.";

    /// <summary>
    /// Writes the bytes to a temp file of its own in the folder, mode 0600, then renames it over <see cref="LocalPath"/>:
    /// a concurrent writer or a create reading the file never sees half of it.
    /// </summary>
    public void Write()
    {
        var temp = Path.Join(directory, $".{profile.FileName}.{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var file = new FileStream(temp, options)) file.Write(profile.Bytes.Span);
            File.Move(temp, LocalPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>True when the options hold exactly one seccomp entry and it is <see cref="SecurityOption"/>: its whole host path.</summary>
    public bool IsTheOnlyProfileIn(IEnumerable<string> securityOptions)
    {
        var profiles = securityOptions.Where(o => o.StartsWith("seccomp", StringComparison.Ordinal)).ToList();
        return profiles is [var only] && only == SecurityOption;
    }

    /// <summary>
    /// The one way a container is created. Writes the file first when it is missing (the engine reads it only at create);
    /// when that write fails, logs <see cref="ProfileNotRewritten"/> once at error level and throws
    /// <see cref="InvalidOperationException"/> with it. When the engine refuses because it can't open the profile, does
    /// the same with <see cref="ProfileNotReadable"/>. Any other refusal is rethrown as it was.
    /// </summary>
    public async Task<CreateContainerResponse> CreateContainerAsync(IDockerClient docker, CreateContainerParameters parameters, CancellationToken ct)
    {
        if (!File.Exists(LocalPath))
        {
            try
            {
                Write();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw Logged(ProfileNotRewritten(directory, HostPath), e);
            }
        }
        try
        {
            return await docker.Containers.CreateContainerAsync(parameters, ct);
        }
        catch (DockerApiException e) when (e.ResponseBody?.Contains(EngineRefusal, StringComparison.Ordinal) == true)
        {
            throw Logged(ProfileNotReadable(HostPath), e);
        }
    }

    /// <summary>The engine's or the file system's own text may say anything: the log and the caller get a fixed one, and the exception's type.</summary>
    private InvalidOperationException Logged(string message, Exception e)
    {
        log.LogError("{Message} ({ExceptionType})", message, e.GetType().Name);
        return new InvalidOperationException(message);
    }
}
