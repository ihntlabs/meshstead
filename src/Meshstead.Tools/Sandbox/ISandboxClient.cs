using Meshstead.Sandbox.Protocol;

namespace Meshstead.Tools;

/// <summary>Thrown when the sandbox can't be reached or refuses. The message is safe to show: it never carries the token.</summary>
public class SandboxUnavailableException(string message) : Exception(message);

/// <summary>
/// The sandbox's own 400: the request reached it and its validation refused it (a wrong kind, an unreadable file, an
/// over-sized export), with its fixed title - the request's badness, not an outage. The title is the sandbox's own words,
/// read only when they are one line, short and free of the token. Derived from <see cref="SandboxUnavailableException"/> with
/// the same message, so every existing catch site still sees exactly what it always did; a caller that distinguishes the two
/// catches this first.
/// </summary>
public class SandboxBadRequestException(string title)
    : SandboxUnavailableException(title is null ? SandboxClient.Refused : $"{SandboxClient.Refused} {title}")
{
    /// <summary>The sandbox's own fixed title, what its 400 problem body carries.</summary>
    public string Title { get; } = title;
}

/// <summary>
/// A restore that started changing the workspace's files and did not finish, as the sandbox marked it: the files are half
/// put back. A restore of a turn's checkpoint keeps its "before undo" copy, which a redo restores.
/// </summary>
public sealed class RestoreIncompleteException(string message) : SandboxUnavailableException(message);

/// <summary>A restore the client stopped waiting for. The sandbox may still finish it.</summary>
public sealed class RestoreTimedOutException() : SandboxUnavailableException(SandboxClient.RestoreTookTooLong);

/// <summary>
/// One file copied out of a workspace: its bytes as a stream, and the size the sandbox said it has. Disposing it ends the
/// download. The stream is the response body: reading it can fail or stall partway, and the caller bounds that.
/// </summary>
public sealed class SandboxExport(Stream content, long size, IDisposable owner) : IAsyncDisposable
{
    public Stream Content { get; } = content;
    public long Size { get; } = size;

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Content.DisposeAsync();
        }
        finally
        {
            owner.Dispose();
        }
    }
}

/// <summary>
/// A workspace as one zip: the response body as a stream, which the caller reads and disposes (disposing it releases the
/// response). The bytes are read as they arrive, and a transfer that breaks after the first byte is an exception from the
/// read (an <see cref="IOException"/> or <see cref="HttpRequestException"/>), never a short stream that ends as if whole:
/// the sandbox aborts the connection to say so. The caller must treat a failed read as a failed download and bound it by time.
/// </summary>
public sealed class SandboxZip(Stream content, IDisposable owner) : IAsyncDisposable
{
    public Stream Content { get; } = content;

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Content.DisposeAsync();
        }
        finally
        {
            owner.Dispose();
        }
    }
}

/// <summary>The previewed TCP port is not listening or the workspace machine is stopped.</summary>
public sealed class PreviewPortClosedException(string message) : SandboxUnavailableException(message);

/// <summary>The sandbox refused to zip a workspace larger than the most it will. Nothing was sent.</summary>
public sealed class WorkspaceTooLargeException(string message) : SandboxUnavailableException(message);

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
    /// One file from the workspace. <paramref name="path"/> is its normalised path inside the workspace (<c>outputs/plot.png</c>,
    /// <c>notes.txt</c>). Null when there is nothing at that path; a refusal (a link, a folder, too large) throws
    /// <see cref="SandboxUnavailableException"/> with the sandbox's title. The caller disposes the result. Errors reading the
    /// body (<see cref="IOException"/>, <see cref="HttpRequestException"/>) are not mapped: the caller bounds the read by
    /// time and counts the bytes against <see cref="SandboxExport.Size"/>.
    /// </summary>
    Task<SandboxExport?> ExportAsync(string workspace, string path, long maxBytes, CancellationToken ct);
    /// <summary>
    /// The workspace's manifest now (<see cref="WorkspaceManifest"/>): every entry with its metadata, for measuring what a turn
    /// changed. Null when there is none a diff could trust - a sandbox from before the route (its 404), one that is over its
    /// entry or output cap (<see cref="WorkspaceManifest.TooMany"/> is never diffed), or a workspace the answer could not be
    /// read from. Throws <see cref="SandboxUnavailableException"/> when the sandbox can't be reached or the walk failed; the
    /// caller treats both as "unmeasured", never as a failed change.
    /// </summary>
    Task<WorkspaceManifest?> ManifestAsync(string workspace, CancellationToken ct) => Task.FromResult<WorkspaceManifest?>(null);

    /// <summary>
    /// What the workspace's files add up to; zeros for one that has none. Throws <see cref="SandboxUnavailableException"/>,
    /// with <see cref="SandboxClient.LifecycleUnsupported"/> for a sandbox from before these routes.
    /// </summary>
    Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct);
    /// <summary>
    /// The whole workspace as a zip, streamed. Throws <see cref="WorkspaceTooLargeException"/> when it is over the most, before
    /// any byte; otherwise as <see cref="UsageAsync"/>. The caller disposes the result.
    /// </summary>
    Task<SandboxZip> ZipAsync(string workspace, CancellationToken ct);
    /// <summary>Stops the workspace's container; its files stay. Succeeds when there is nothing to stop.</summary>
    Task StopAsync(string workspace, CancellationToken ct);
    /// <summary>Removes the container, the files and the checkpoints. Safe to repeat: a workspace that is not there is deleted.</summary>
    Task DeleteWorkspaceAsync(string workspace, CancellationToken ct);
    /// <summary>Deletes the checkpoints' files, in requests of at most <see cref="SandboxLimits.MaxCheckpointIds"/>. Ids that are not there are fine.</summary>
    Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct);

    /// <summary>
    /// Enumerates workspace keys stored on the managed sandbox for orphan reconciliation.
    /// Returns <c>null</c> when unsupported (protocol &lt; 12 or no managed sandbox configured).
    /// </summary>
    Task<IReadOnlyList<string>?> ListWorkspacesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>?>(null);

    /// <summary>Lists listening TCP ports inside an already-running workspace machine without waking stopped machines.</summary>
    Task<ListeningPorts> ListPortsAsync(string workspace, CancellationToken ct) =>
        Task.FromResult(new ListeningPorts([], Running: false));

    /// <summary>Opens a bidirectional byte stream into an already-running workspace machine's loopback TCP port.</summary>
    Task<Stream> OpenTcpAsync(string workspace, int port, CancellationToken ct) =>
        Task.FromException<Stream>(new SandboxUnavailableException("Live preview is not available."));

    Task<EditFileResult> EditFileAsync(string workspace, string path, EditFileRequest request, CancellationToken ct) =>
        Task.FromException<EditFileResult>(new SandboxUnavailableException("File editing is not available."));

    Task<SearchFilesResult> SearchFilesAsync(string workspace, SearchFilesRequest request, CancellationToken ct) =>
        Task.FromException<SearchFilesResult>(new SandboxUnavailableException("Workspace search is not available."));

    Task<StartProcessResult> StartProcessAsync(string workspace, StartProcessRequest request, CancellationToken ct) =>
        Task.FromException<StartProcessResult>(new SandboxUnavailableException("Background processes are not available."));

    Task<ProcessListResult> ListProcessesAsync(string workspace, CancellationToken ct) =>
        Task.FromException<ProcessListResult>(new SandboxUnavailableException("Background processes are not available."));

    Task<ProcessLogsResult?> GetProcessAsync(string workspace, string id, int tailLines, CancellationToken ct) =>
        Task.FromException<ProcessLogsResult?>(new SandboxUnavailableException("Background processes are not available."));

    Task<bool> SendProcessInputAsync(string workspace, string id, ProcessInputRequest request, CancellationToken ct) =>
        Task.FromException<bool>(new SandboxUnavailableException("Background processes are not available."));

    Task<BackgroundProcessInfo?> KillProcessAsync(string workspace, string id, CancellationToken ct) =>
        Task.FromException<BackgroundProcessInfo?>(new SandboxUnavailableException("Background processes are not available."));
}
