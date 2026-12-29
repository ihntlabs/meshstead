using System.Reflection;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// The runner of a service with no backend (<see cref="BackendKind.None"/>: <c>auto</c> on a host that does not give the sandbox
/// <c>/dev/kvm</c>). Its status says why, with no image; the API refuses every workspace route with the same sentence before any call
/// here, so nothing else is ever asked of it, and each other call throws that sentence.
/// </summary>
internal sealed class NoBackendRunner(string reason) : ISandboxRunner
{
    private static readonly string Version =
        typeof(NoBackendRunner).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    public Task<SandboxStatus> StatusAsync(CancellationToken ct) =>
        Task.FromResult(new SandboxStatus(Version, ImagePresent: false, Warnings: [reason], Protocol: SandboxProtocol.Current, Isolation: null));

    public void SetMachineFlag(string workspace, bool? containers) { }

    public Task<RunResult> RunAsync(RunSpec spec, CancellationToken ct) => Refuse<RunResult>();
    public Task<RawRunResult> RunRawAsync(RunSpec spec, CancellationToken ct) => Refuse<RawRunResult>();
    public Task<StreamedRunEnd> RunStreamedAsync(RunSpec spec, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onStdout, CancellationToken ct) =>
        Refuse<StreamedRunEnd>();
    public Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct) => Refuse<bool>();
    public Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct) => Refuse<WorkspaceUsage>();
    public Task StopAsync(string workspace, CancellationToken ct) => Refuse<bool>();
    public Task DeleteWorkspaceAsync(string workspace, CancellationToken ct) => Refuse<bool>();
    public Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct) => Refuse<bool>();
    public Task<IReadOnlyList<string>> ListWorkspacesAsync(CancellationToken ct) => Refuse<IReadOnlyList<string>>();
    public Task<ListeningPorts> ListPortsAsync(string workspace, CancellationToken ct) => Refuse<ListeningPorts>();
    public Task<Stream> OpenTcpAsync(string workspace, int port, CancellationToken ct) => Refuse<Stream>();

    private Task<T> Refuse<T>() => Task.FromException<T>(new InvalidOperationException(reason));
}

/// <summary>
/// The egress placement of a service with no backend: no workspace runs, so no socket is ever made. Its folder is the neutral setting's,
/// as the others' are, for the folder warning on <c>/status</c>.
/// </summary>
internal sealed class NoEgressPlacement(SandboxSettings settings) : IEgressPlacement
{
    public string DirectoryOnHost { get; } = Path.GetFullPath(string.IsNullOrEmpty(settings.EgressDirectoryOnHost) ? settings.EgressDirectory : settings.EgressDirectoryOnHost);

    public string FolderPath(string key) => throw new InvalidOperationException("No backend runs here, so no workspace socket is made.");

    public string SocketName => EgressSocketNames.Container;

    public UnixFileMode FolderMode => UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public UnixFileMode SocketMode => UnixFileMode.UserRead | UnixFileMode.UserWrite;
}
