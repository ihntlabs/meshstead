using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Containers;

/// <summary>
/// Where a workspace container's network socket is: <c>&lt;EgressDirectory&gt;/&lt;key&gt;/egress.sock</c>, in a folder of its own, mode
/// 0755 (the container's user needs to pass through it), the socket 0666 (the container's user is not the sandbox user). Podman binds
/// the key's folder into the key's container read-only, by the path the host sees it at (<see cref="HostFolder"/>; the two differ
/// when the service itself runs in a container).
/// </summary>
internal sealed class ContainerEgressPlacement : IEgressPlacement
{
    private const UnixFileMode Mode0755 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead
        | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
    private const UnixFileMode Mode0666 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite;

    private readonly string _directory;
    private readonly string _onHost;

    public ContainerEgressPlacement(SandboxSettings settings, ContainerSettings container)
    {
        _directory = Path.GetFullPath(settings.EgressDirectory);
        _onHost = string.IsNullOrEmpty(container.EgressDirectoryOnHost) ? _directory : Path.GetFullPath(container.EgressDirectoryOnHost);
    }

    public string DirectoryOnHost => _onHost;

    public string FolderPath(string key) => Path.Join(_directory, Checked(key));

    /// <summary>The socket's name in its key's folder: the name the service's egress settings measure the longest socket path with.</summary>
    public string SocketName => EgressSocketNames.Container;

    public UnixFileMode FolderMode => Mode0755;

    public UnixFileMode SocketMode => Mode0666;

    /// <summary>The folder Podman mounts into <paramref name="key"/>'s container: its own folder, as the host sees it.</summary>
    public string HostFolder(string key) => Path.Join(_onHost, Checked(key));

    /// <summary>The key, when it is a workspace key: its folder's name, so no other name (<c>..</c>, a slash) can reach another path.</summary>
    private static string Checked(string key) =>
        WorkspaceKey.IsValid(key) ? key : throw new ArgumentException("Not a workspace key.", nameof(key));
}
