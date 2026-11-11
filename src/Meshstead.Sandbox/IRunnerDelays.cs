namespace Meshstead.Sandbox;

/// <summary>
/// The one seam tests use to make a container start or a snapshot slow, or to pause a command at a point where it races
/// another call. Nothing else in the runner is stubbed.
/// </summary>
internal interface IRunnerDelays
{
    /// <summary>Before the workspace's container is made ready. Counts against the request's budget.</summary>
    Task BeforeContainerReadyAsync();
    /// <summary>Before a checkpoint snapshot (Task 5).</summary>
    Task BeforeSnapshotAsync();
    /// <summary>After a command has found nothing holding new commands out, and before it waits for its workspace's lock.</summary>
    Task BeforeWorkspaceLockAsync() => Task.CompletedTask;
}

internal sealed class NoRunnerDelays : IRunnerDelays
{
    public Task BeforeContainerReadyAsync() => Task.CompletedTask;
    public Task BeforeSnapshotAsync() => Task.CompletedTask;
}
