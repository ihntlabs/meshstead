namespace Meshstead.Sandbox;

/// <summary>The one seam tests use to make a container start or a snapshot slow. Nothing else in the runner is stubbed.</summary>
internal interface IRunnerDelays
{
    /// <summary>Before the workspace's container is made ready. Counts against the request's budget.</summary>
    Task BeforeContainerReadyAsync();
    /// <summary>Before a checkpoint snapshot (Task 5).</summary>
    Task BeforeSnapshotAsync();
}

internal sealed class NoRunnerDelays : IRunnerDelays
{
    public Task BeforeContainerReadyAsync() => Task.CompletedTask;
    public Task BeforeSnapshotAsync() => Task.CompletedTask;
}
