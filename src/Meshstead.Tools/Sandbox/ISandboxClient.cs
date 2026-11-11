using Meshstead.Sandbox.Protocol;

namespace Meshstead.Tools;

/// <summary>Thrown when the sandbox can't be reached or refuses. The message is safe to show: it never carries the token.</summary>
public sealed class SandboxUnavailableException(string message) : Exception(message);

public interface ISandboxClient
{
    Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct);
    /// <summary>Null when there is no such file.</summary>
    Task<FileContent?> ReadFileAsync(string workspace, string path, CancellationToken ct);
    Task<WriteFileResult> WriteFileAsync(string workspace, string path, WriteFileRequest request, CancellationToken ct);
    /// <summary>Null when there is no such folder.</summary>
    Task<FileListing?> ListAsync(string workspace, string path, CancellationToken ct);
    /// <summary>False when there is no such checkpoint.</summary>
    Task<bool> RestoreAsync(string workspace, string checkpoint, CancellationToken ct);
    Task<SandboxStatus> StatusAsync(CancellationToken ct);
}
