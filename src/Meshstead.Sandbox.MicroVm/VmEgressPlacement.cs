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
    private readonly string _onHost;

    public VmEgressPlacement(SandboxSettings settings)
    {
        _vmDirectory = Path.GetFullPath(settings.VmFolder);
        _prefix = settings.Prefix;
        var directory = Path.GetFullPath(settings.EgressDirectory);
        _onHost = string.IsNullOrEmpty(settings.EgressDirectoryOnHost) ? directory : Path.GetFullPath(settings.EgressDirectoryOnHost);
    }

    public string DirectoryOnHost => _onHost;

    public string FolderPath(string key) =>
        MachineFolders.For(_vmDirectory, _prefix, WorkspaceKey.IsValid(key) ? key : throw new ArgumentException("Not a workspace key.", nameof(key))).Sock;

    public string SocketName => "v_" + MachineFolders.EgressPort.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public UnixFileMode FolderMode => Mode0700;

    public UnixFileMode SocketMode => Mode0700;
}
