namespace Meshstead.Sandbox;

/// <summary>
/// Removes the containers a previous start left behind before the service serves its first request (a person's kept machines
/// are stopped and kept instead), then every <see cref="Interval"/> puts to sleep, or stops and removes, the workspace
/// containers that have been idle for longer than <see cref="SandboxSettings.IdleSeconds"/>
/// (<see cref="WorkspaceMachines.ReapIdleAsync"/>). Registered only with the container runner, and after it, so the engine
/// checks have passed when it starts.
/// </summary>
sealed class IdleReaper(SandboxRunner runner, TimeProvider time, ILogger<IdleReaper> log) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>The orphans are gone before the host starts listening: a request cannot reuse one that is about to be removed.</summary>
    public override async Task StartAsync(CancellationToken ct)
    {
        await runner.Machines.ReapOrphansAsync(ct);
        await base.StartAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stopping))
            {
                try
                {
                    await runner.Machines.ReapIdleAsync(stopping);
                }
                catch (Exception e) when (!stopping.IsCancellationRequested)
                {
                    // The next tick tries again; one failed pass must not stop the service.
                    log.LogWarning("Reaping idle workspace containers failed: {ExceptionType}", e.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }
}
