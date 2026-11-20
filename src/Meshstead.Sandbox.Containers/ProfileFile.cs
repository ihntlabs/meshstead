using System.Security.Cryptography;
using System.Text;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace Meshstead.Sandbox.Containers;

/// <summary>
/// The profile as Podman reads it: written by this service into a folder it shares with Podman, named by its hash.
/// <paramref name="directory"/> is that folder as the service sees it, <paramref name="directoryOnHost"/> the same folder
/// as Podman sees it (they differ when the service runs in a container). Every container the sandbox starts is created
/// through <see cref="CreateContainerAsync"/>, and every seal checks <see cref="IsTheOnlyProfileIn"/>.
/// <para>
/// Beside it, the three fixed files a private workspace's container binds read-only in place of the engine's writable
/// ones, which sit on the sandbox account's runtime tmpfs where root could fill them (<see cref="SealProfile.Private"/>):
/// <see cref="Hosts"/>, <see cref="Hostname"/> and an empty <c>/run/.containerenv</c>, each named by its hash too, so a
/// container bound to other bytes differs from the seal.
/// </para>
/// <para>
/// And the machine profile (<see cref="SeccompProfile.Machine"/>), the one a <see cref="SealProfile.Machine"/> container is created
/// under, written beside the pinned one the same way: <see cref="MachineSecurityOption"/>.
/// </para>
/// </summary>
sealed class ProfileFile(SeccompProfile profile, string directory, string directoryOnHost, ILogger log)
{
    /// <summary>The engine's text when it cannot open the profile: <c>container create: opening seccomp profile failed: open …</c>.</summary>
    private const string EngineRefusal = "seccomp profile";

    /// <summary>The fixed <c>/etc/hosts</c> of a private workspace: <c>localhost</c> only (the runtime image ships the same).</summary>
    public const string Hosts = "127.0.0.1 localhost\n::1 localhost\n";
    /// <summary>The fixed <c>/etc/hostname</c> of a private workspace, matching its <see cref="SealFlags.PrivateHostname"/>.</summary>
    public const string Hostname = SealFlags.PrivateHostname + "\n";

    private static readonly byte[] HostsBytes = Encoding.ASCII.GetBytes(Hosts);
    private static readonly byte[] HostnameBytes = Encoding.ASCII.GetBytes(Hostname);
    private static readonly string HostsFileName = "etc-hosts-" + Convert.ToHexStringLower(SHA256.HashData(HostsBytes))[..16];
    private static readonly string HostnameFileName = "etc-hostname-" + Convert.ToHexStringLower(SHA256.HashData(HostnameBytes))[..16];
    /// <summary>Empty: tools that ask whether they run in a container test only that the file exists.</summary>
    private static readonly string ContainerenvFileName = "run-containerenv-" + Convert.ToHexStringLower(SHA256.HashData([]))[..16];
    /// <summary>Empty: bound read-only over a room machine's <c>/etc/sudoers.d/agent</c>, so <c>sudo</c> finds no rule there.</summary>
    private static readonly string SudoersFileName = "sudoers-empty-" + Convert.ToHexStringLower(SHA256.HashData([]))[..16];

    public string LocalPath { get; } = Path.Join(directory, profile.FileName);
    public string HostPath { get; } = Path.Join(directoryOnHost, profile.FileName);
    public string SecurityOption => "seccomp=" + HostPath;
    /// <summary>Where Podman reads the machine profile (<see cref="SeccompProfile.Machine"/>).</summary>
    public string MachineHostPath { get; } = Path.Join(directoryOnHost, SeccompProfile.Machine.FileName);
    /// <summary>The seccomp option of a <see cref="SealProfile.Machine"/> container: the machine profile, by its whole host path.</summary>
    public string MachineSecurityOption => "seccomp=" + MachineHostPath;
    /// <summary>Where Podman reads the fixed <c>hosts</c> file a private container binds read-only at <c>/etc/hosts</c>.</summary>
    public string HostsHostPath { get; } = Path.Join(directoryOnHost, HostsFileName);
    /// <summary>Where Podman reads the fixed <c>hostname</c> file a private container binds read-only at <c>/etc/hostname</c>.</summary>
    public string HostnameHostPath { get; } = Path.Join(directoryOnHost, HostnameFileName);
    /// <summary>Where Podman reads the empty file a private container binds read-only at <c>/run/.containerenv</c>.</summary>
    public string ContainerenvHostPath { get; } = Path.Join(directoryOnHost, ContainerenvFileName);
    /// <summary>Where Podman reads the empty file a room machine binds read-only at <see cref="SealFlags.SudoersPath"/>.</summary>
    public string SudoersHostPath { get; } = Path.Join(directoryOnHost, SudoersFileName);

    public static string ProfileNotReadable(string hostPath) =>
        $"Podman can't open the seccomp profile at {hostPath}: the path is wrong, or Podman's user can't read the file. Sandbox:SharedDirectoryOnHost must be the folder Sandbox:SharedDirectory as Podman sees it, and the file is readable only by the user the service runs as; under Docker Compose both folders come from MESHSTEAD_PODMAN_DIR and the service runs as the socket's owner.";

    public static string ProfileNotRewritten(string folder, string hostPath) =>
        $"The seccomp profile at {hostPath} was missing, and the sandbox can't write it again into {folder}. Sandbox:SharedDirectory must be a folder the service can write; under Docker Compose it is the Podman socket's folder, mounted read-write at /run/podman.";

    /// <summary>
    /// Writes the profile and the machine profile (mode 0600: only Podman reads them) and the four fixed files (mode 0644: the agent reads them
    /// inside the container, where they belong to container root), each to a temp file of its own in the folder, then
    /// renamed over its name: a concurrent writer or a create reading a file never sees half of it.
    /// </summary>
    public void Write()
    {
        WriteOne(profile.FileName, profile.Bytes.Span, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        WriteOne(SeccompProfile.Machine.FileName, SeccompProfile.Machine.Bytes.Span, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        const UnixFileMode readable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        WriteOne(HostsFileName, HostsBytes, readable);
        WriteOne(HostnameFileName, HostnameBytes, readable);
        WriteOne(ContainerenvFileName, [], readable);
        WriteOne(SudoersFileName, [], readable);
    }

    private void WriteOne(string name, ReadOnlySpan<byte> bytes, UnixFileMode mode)
    {
        var target = Path.Join(directory, name);
        // A create whose bind source is missing makes Podman leave an empty folder at that path, which no rename can
        // replace. An empty one is removed; one with anything in it is not this service's, and the write fails.
        if (Directory.Exists(target)) Directory.Delete(target, recursive: false);
        var temp = Path.Join(directory, $".{name}.{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = mode;
        try
        {
            using (var file = new FileStream(temp, options)) file.Write(bytes);
            // The umask may have taken bits the agent needs (0644's read for others).
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, mode);
            File.Move(temp, target, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>
    /// True when the options hold exactly one seccomp entry and it is <see cref="SecurityOption"/> (or, for a machine,
    /// <see cref="MachineSecurityOption"/>): its whole host path.
    /// </summary>
    public bool IsTheOnlyProfileIn(IEnumerable<string> securityOptions, bool machine = false)
    {
        var profiles = securityOptions.Where(o => o.StartsWith("seccomp", StringComparison.Ordinal)).ToList();
        return profiles is [var only] && only == (machine ? MachineSecurityOption : SecurityOption);
    }

    /// <summary>
    /// The one way a container is created. Writes the file first when it is missing (the engine reads it only at create);
    /// when that write fails, logs <see cref="ProfileNotRewritten"/> once at error level and throws
    /// <see cref="InvalidOperationException"/> with it. When the engine refuses because it can't open the profile, does
    /// the same with <see cref="ProfileNotReadable"/>. Any other refusal is rethrown as it was.
    /// </summary>
    public async Task<CreateContainerResponse> CreateContainerAsync(IDockerClient docker, CreateContainerParameters parameters, CancellationToken ct)
    {
        if (new[] { profile.FileName, SeccompProfile.Machine.FileName, HostsFileName, HostnameFileName, ContainerenvFileName, SudoersFileName }.Any(name => !File.Exists(Path.Join(directory, name))))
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
            var machine = parameters.HostConfig?.SecurityOpt?.Contains(MachineSecurityOption) == true;
            throw Logged(ProfileNotReadable(machine ? MachineHostPath : HostPath), e);
        }
    }

    /// <summary>The engine's or the file system's own text may say anything: the log and the caller get a fixed one, and the exception's type.</summary>
    private InvalidOperationException Logged(string message, Exception e)
    {
        log.LogError("{Message} ({ExceptionType})", message, e.GetType().Name);
        return new InvalidOperationException(message);
    }
}
