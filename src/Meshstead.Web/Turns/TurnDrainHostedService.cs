using Meshstead.Turns;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meshstead.Web.Turns;

/// <summary>
/// Hooks <see cref="IHostApplicationLifetime.ApplicationStopping"/> and <see cref="IHostedLifecycleService.StoppingAsync"/>
/// so new turns defer and in-flight turn/tool executions drain cleanly before Wolverine and PostgreSQL connections shut down.
/// </summary>
public sealed class TurnDrainHostedService(
    TurnDrainCoordinator coordinator,
    IHostApplicationLifetime lifetime,
    ILogger<TurnDrainHostedService> logger) : IHostedLifecycleService
{
    private CancellationTokenRegistration _stoppingRegistration;

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        _stoppingRegistration = lifetime.ApplicationStopping.Register(coordinator.RequestStop);
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        coordinator.RequestStop();
        var active = coordinator.ActiveCount;
        if (active == 0)
        {
            logger.LogInformation("Shutdown drain: no active turn steps in flight.");
            return;
        }

        logger.LogInformation(
            "Shutdown drain: waiting up to {TimeoutSeconds}s for {ActiveCount} in-flight turn step(s) to finish.",
            (int)coordinator.DrainTimeout.TotalSeconds,
            active);

        var result = await coordinator.BeginDrainAsync(cancellationToken);
        if (result.TimedOut)
        {
            logger.LogWarning(
                "Shutdown drain timed out after {ElapsedMs}ms with {RemainingCount} active turn step(s) still running.",
                (long)result.Elapsed.TotalMilliseconds,
                result.RemainingActive);
        }
        else
        {
            logger.LogInformation(
                "Shutdown drain completed cleanly: {DrainedCount} turn step(s) finished in {ElapsedMs}ms.",
                result.InitialActive,
                (long)result.Elapsed.TotalMilliseconds);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stoppingRegistration.Dispose();
        return Task.CompletedTask;
    }

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
