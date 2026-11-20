using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>
/// Where a microVM's network socket is: <c>&lt;vm&gt;/k/&lt;id16&gt;/sock/v_3128</c>, the name cloud-hypervisor connects to when the guest
/// connects to the host (CID 2) on port 3128 (<see cref="MachineFolders.EgressSocket"/>). The placement owns the whole <c>sock/</c>
/// folder (it holds the VMM's own vsock socket <c>v</c> too), never a disk, so closing a key's socket deletes nothing a workspace or a
/// layer is made of. Folder and socket are 0700: the VMM is the service's own child, with its uid, inside the same container, so
/// the mode separates nothing between them and none is needed for anyone else.
/// </summary>
public sealed class VmEgressPlacement : IEgressPlacement
{
    private const UnixFileMode Mode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly string _vmDirectory;
    private readonly string _prefix;

    public VmEgressPlacement(SandboxSettings settings)
    {
        _vmDirectory = Path.GetFullPath(settings.VmFolder);
        _prefix = settings.Prefix;
    }

    public string FolderPath(string key) =>
        MachineFolders.For(_vmDirectory, _prefix, WorkspaceKey.IsValid(key) ? key : throw new ArgumentException("Not a workspace key.", nameof(key))).Sock;

    public string SocketName => "v_" + MachineFolders.EgressPort.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public UnixFileMode FolderMode => Mode0700;

    public UnixFileMode SocketMode => Mode0700;
}

/// <summary>
/// The service's own operations in a machine's <c>sock/</c> folder, all in one place. cloud-hypervisor's landlock gives a VMM write
/// access there (it makes its sockets in it), so an escaped VMM can plant entries in it; no operation here follows a symlink. The
/// fuller rules (opens through a folder descriptor, a planted symlink as a takeover) are the next step's, and change only this class.
/// </summary>
internal static class VmSockets
{
    /// <summary>
    /// Removes what a VMM left at <paramref name="path"/> before a new one makes its socket there: a socket, a file, or a symlink (the
    /// link itself is removed: unlink never follows one). A folder there is refused. Nothing there is not an error.
    /// </summary>
    public static void RemoveStale(string path)
    {
        if (new FileInfo(path).LinkTarget is null && Directory.Exists(path))
            throw new IOException($"The machine's socket folder holds a folder named {Path.GetFileName(path)}.");
        File.Delete(path);
    }

    /// <summary>The path the service connects to for the guest's agent (the VMM's own vsock socket, <c>sock/v</c>).</summary>
    public static string AgentPath(MachineFolders folders) => folders.VsockSocket;
}
