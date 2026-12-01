using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests.Egress;

/// <summary>Simple per-key socket placement under <see cref="SandboxSettings.EgressDirectory"/> for neutral egress and machine tests.</summary>
internal sealed class TestEgressPlacement(SandboxSettings settings) : IEgressPlacement
{
    private static readonly UnixFileMode Mode0755 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
    private static readonly UnixFileMode Mode0666 = UnixFileMode.UserRead | UnixFileMode.UserWrite
        | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite;

    private readonly string _directory = Path.GetFullPath(settings.EgressDirectory);
    private readonly string _onHost = string.IsNullOrEmpty(settings.EgressDirectoryOnHost)
        ? Path.GetFullPath(settings.EgressDirectory)
        : Path.GetFullPath(settings.EgressDirectoryOnHost);

    public string DirectoryOnHost => _onHost;

    public string FolderPath(string key) => WorkspaceKey.IsValid(key)
        ? Path.Join(_directory, key)
        : throw new ArgumentException("Not a workspace key.", nameof(key));

    public string SocketName => EgressSocketNames.Container;
    public UnixFileMode FolderMode => Mode0755;
    public UnixFileMode SocketMode => Mode0666;
}
