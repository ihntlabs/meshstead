using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Container;

/// <summary>
/// Where the in-sandbox container runner places each workspace's egress Unix socket (<c>&lt;EgressDirectory&gt;/&lt;key&gt;/egress.sock</c>),
/// owned by the sandbox service user (<c>0700</c> folder, <c>0600</c> socket).
/// </summary>
internal sealed class ContainerEgressPlacement(SandboxSettings settings) : IEgressPlacement
{
    public string FolderPath(string key) => Path.Join(settings.EgressDirectory, key);

    public string DirectoryOnHost => Path.GetFullPath(
        string.IsNullOrEmpty(settings.EgressDirectoryOnHost) ? settings.EgressDirectory : settings.EgressDirectoryOnHost);

    public string SocketName => EgressSocketNames.Container;

    public UnixFileMode FolderMode => UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public UnixFileMode SocketMode => UnixFileMode.UserRead | UnixFileMode.UserWrite;
}
