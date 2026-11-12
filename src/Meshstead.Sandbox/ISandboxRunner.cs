using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>Runs commands in workspace containers. Knows nothing about files: the API turns each file operation into a <see cref="RunSpec"/> through <see cref="FileArgv"/>.</summary>
public interface ISandboxRunner
{
    /// <summary>Runs in the workspace's container. With a checkpoint id, makes that checkpoint first unless it exists.</summary>
    Task<RunResult> RunAsync(RunSpec spec, CancellationToken ct);
    /// <summary>As <see cref="RunAsync"/>, with stdout kept as the bytes the command wrote (up to the spec's output cap), not decoded.</summary>
    Task<RawRunResult> RunRawAsync(RunSpec spec, CancellationToken ct);
    /// <summary>
    /// False when there is no such checkpoint. <paramref name="replaceCopy"/>: save the files as they are now as the
    /// "before undo" copy even when one is there already; otherwise one already there is kept.
    /// </summary>
    Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct);
    /// <summary>A restore that keeps any "before undo" copy already there.</summary>
    Task<bool> RestoreAsync(string workspace, string checkpoint, CancellationToken ct) => RestoreAsync(workspace, checkpoint, false, ct);
    Task<SandboxStatus> StatusAsync(CancellationToken ct);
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
