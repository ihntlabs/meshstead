using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>Runs commands in workspace containers. Knows nothing about files: the API turns each file operation into a <see cref="RunSpec"/> through <see cref="FileArgv"/>.</summary>
public interface ISandboxRunner
{
    /// <summary>Runs in the workspace's container. With a checkpoint id, makes that checkpoint first unless it exists.</summary>
    Task<RunResult> RunAsync(RunSpec spec, CancellationToken ct);
    /// <summary>False when there is no such checkpoint.</summary>
    Task<bool> RestoreAsync(string workspace, string checkpoint, CancellationToken ct);
    Task<SandboxStatus> StatusAsync(CancellationToken ct);
}
