using Meshstead.Sandbox.Protocol;

namespace Meshstead.Tools;

/// <summary>Thrown when the sandbox can't be reached or refuses. The message is safe to show: it never carries the token.</summary>
public class SandboxUnavailableException(string message) : Exception(message);

/// <summary>
/// A restore that started changing the workspace's files and did not finish, as the sandbox marked it: the files are half
/// put back. A restore of a turn's checkpoint keeps its "before undo" copy, which a redo restores.
/// </summary>
public sealed class RestoreIncompleteException(string message) : SandboxUnavailableException(message);

/// <summary>A restore the client stopped waiting for. The sandbox may still finish it.</summary>
public sealed class RestoreTimedOutException() : SandboxUnavailableException(SandboxClient.RestoreTookTooLong);

public interface ISandboxClient
{
    Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct);
    /// <summary>Null when there is no such file.</summary>
    Task<FileContent?> ReadFileAsync(string workspace, string path, CancellationToken ct);
    Task<WriteFileResult> WriteFileAsync(string workspace, string path, WriteFileRequest request, CancellationToken ct);
    /// <summary>Null when there is no such folder.</summary>
    Task<FileListing?> ListAsync(string workspace, string path, CancellationToken ct);
    /// <summary>
    /// False when there is no such checkpoint. <paramref name="replaceCopy"/>: for a turn's checkpoint, save the files as
    /// they are now as its "before undo" copy even when one is there already; otherwise one already there is kept.
    /// </summary>
    Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct);
    /// <summary>A restore that keeps any "before undo" copy already there.</summary>
    Task<bool> RestoreAsync(string workspace, string checkpoint, CancellationToken ct) => RestoreAsync(workspace, checkpoint, false, ct);
    Task<SandboxStatus> StatusAsync(CancellationToken ct);
    /// <summary>
    /// The workspace's fingerprint now (<see cref="WorkspaceFingerprint"/>), or null when it can't be taken, including by a
    /// sandbox from before fingerprints. Throws <see cref="SandboxUnavailableException"/> when the sandbox can't be reached.
    /// </summary>
    Task<string?> FingerprintAsync(string workspace, CancellationToken ct) => Task.FromResult<string?>(null);
}
