using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>Runs commands in workspace containers. Knows nothing about files: the API turns each file operation into a <see cref="RunSpec"/> through <see cref="FileArgv"/>.</summary>
public interface ISandboxRunner
{
    /// <summary>
    /// Runs in the workspace's container. With a checkpoint id, makes that checkpoint first unless it exists
    /// (<see cref="RunResult.Checkpoint"/> says what became of it).
    /// </summary>
    Task<RunResult> RunAsync(RunSpec spec, CancellationToken ct);
    /// <summary>As <see cref="RunAsync"/>, with stdout kept as the bytes the command wrote (up to the spec's output cap), not decoded.</summary>
    Task<RawRunResult> RunRawAsync(RunSpec spec, CancellationToken ct);
    /// <summary>
    /// As <see cref="RunAsync"/>, with stdout handed to <paramref name="onStdout"/> piece by piece as the command writes it,
    /// each piece taken before the next is read, and nothing kept (the spec's output cap does not apply to it). Stderr is
    /// discarded. The memory handed over is valid only until the returned task completes. The timeout, the process-group
    /// kill and the in-flight accounting are <see cref="RunAsync"/>'s. When <paramref name="onStdout"/> throws, the command is
    /// ended and this throws <see cref="OperationCanceledException"/>.
    /// </summary>
    Task<StreamedRunEnd> RunStreamedAsync(RunSpec spec, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onStdout, CancellationToken ct);
    /// <summary>
    /// False when there is no such checkpoint. <paramref name="replaceCopy"/>: save the files as they are now as the
    /// "before undo" copy even when one is there already; otherwise one already there is kept.
    /// </summary>
    Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct);
    /// <summary>A restore that keeps any "before undo" copy already there.</summary>
    Task<bool> RestoreAsync(string workspace, string checkpoint, CancellationToken ct) => RestoreAsync(workspace, checkpoint, false, ct);
    Task<SandboxStatus> StatusAsync(CancellationToken ct);
    /// <summary>
    /// Records what the latest request for the workspace said about containers inside its machine (<see cref="MachineHeader"/>): the flag
    /// the workspace's container is made with and held to from now on, or null when the request said nothing, which holds an existing
    /// container to the flag it has. Called by the API before the request's own call; last writer wins.
    /// </summary>
    void SetMachineFlag(string workspace, bool? containers);
    /// <summary>
    /// The regular files in the workspace and their sizes, links never followed or counted (<see cref="UsageArgv"/>). A workspace
    /// whose volume does not exist is (0, 0, false), and nothing is created for it.
    /// </summary>
    Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct);
    /// <summary>Removes the workspace's container, ending what runs in it. Both volumes stay. No container is not an error.</summary>
    Task StopAsync(string workspace, CancellationToken ct);
    /// <summary>
    /// Removes the workspace's container, its workspace volume and its checkpoint volume, for good. Waits for commands in flight
    /// no longer than <see cref="WorkspaceMachines.RemoveTimeout"/>, then ends them. Any of the three missing is not an error.
    /// </summary>
    Task DeleteWorkspaceAsync(string workspace, CancellationToken ct);
    /// <summary>Removes the named checkpoints from the workspace's checkpoint volume. A checkpoint or volume that is not there is not an error.</summary>
    Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct);
    /// <summary>Enumerates valid stored workspace keys (deduplicated and sorted ordinally) for orphan reconciliation.</summary>
    Task<IReadOnlyList<string>> ListWorkspacesAsync(CancellationToken ct);
    /// <summary>Lists TCP ports listening inside an already-running workspace machine; returns empty with <c>Running: false</c> without waking stopped machines.</summary>
    Task<ListeningPorts> ListPortsAsync(string workspace, CancellationToken ct);
    /// <summary>Opens a raw bidirectional TCP stream into an already-running workspace machine's loopback port.</summary>
    Task<Stream> OpenTcpAsync(string workspace, int port, CancellationToken ct);
}

/// <summary>
/// A run whose stdout is the command's bytes, as it wrote them (up to the spec's cap): what an export needs, where a
/// decoded <see cref="RunResult"/> would replace invalid UTF-8. Everything else is as in <see cref="RunResult"/>.
/// </summary>
public sealed record RawRunResult(int ExitCode, ReadOnlyMemory<byte> Stdout, string Stderr, RunEnd End, bool OutputCut, CheckpointState Checkpoint = CheckpointState.None)
{
    /// <summary>As <see cref="RunResult.TimedOut"/>.</summary>
    public bool TimedOut => End is RunEnd.TimedOut or RunEnd.NotStarted or RunEnd.Unanswered;
}

/// <summary>How a streamed run ended, and how many bytes of stdout <see cref="ISandboxRunner.RunStreamedAsync"/> handed on.</summary>
public sealed record StreamedRunEnd(int ExitCode, RunEnd End, long Bytes)
{
    /// <summary>As <see cref="RunResult.TimedOut"/>.</summary>
    public bool TimedOut => End is RunEnd.TimedOut or RunEnd.NotStarted or RunEnd.Unanswered;
}
