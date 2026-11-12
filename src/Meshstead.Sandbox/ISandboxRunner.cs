using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>Runs commands in workspace containers. Knows nothing about files: the API turns each file operation into a <see cref="RunSpec"/> through <see cref="FileArgv"/>.</summary>
public interface ISandboxRunner
{
    /// <summary>
    /// Runs in the workspace's container. With a checkpoint id, makes that checkpoint first unless it exists; when this call
    /// made it, the result carries the workspace's fingerprint as it was then (<see cref="RunResult.Fingerprint"/>).
    /// </summary>
    Task<RunResult> RunAsync(RunSpec spec, CancellationToken ct);
    /// <summary>
    /// False when there is no such checkpoint. <paramref name="replaceCopy"/>: save the files as they are now as the
    /// "before undo" copy even when one is there already; otherwise one already there is kept.
    /// </summary>
    Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct);
    /// <summary>A restore that keeps any "before undo" copy already there.</summary>
    Task<bool> RestoreAsync(string workspace, string checkpoint, CancellationToken ct) => RestoreAsync(workspace, checkpoint, false, ct);
    Task<SandboxStatus> StatusAsync(CancellationToken ct);
    /// <summary>
    /// The workspace's fingerprint (<see cref="WorkspaceFingerprint"/>) as it is now, or null when it can't be taken. Throws
    /// only when <paramref name="ct"/> is cancelled.
    /// </summary>
    Task<string?> FingerprintAsync(string workspace, CancellationToken ct);
}
