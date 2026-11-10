using JasperFx;
using Marten.Exceptions;

namespace Porchlight.Turns;

/// <summary>
/// Retries a commit that lost a lock race. A finished reply cost a model call, so a transient lock
/// conflict on the thread stream must not throw it away. Only the two conflict types are retried;
/// every other failure, and the conflict once the delays run out, is rethrown as it was.
/// </summary>
public static class CommitRetry
{
    /// <summary>Waits between attempts in production: five retries, a little over seven seconds in all.</summary>
    public static readonly IReadOnlyList<TimeSpan> ProductionDelays =
    [
        TimeSpan.FromSeconds(0.2), TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4),
    ];

    /// <summary>
    /// Runs <paramref name="commit"/>; after a lock conflict waits the next delay and runs it again.
    /// The commit must be a whole unit of work that opens its own session each time it runs.
    /// </summary>
    public static async Task RunAsync(Func<Task> commit, IReadOnlyList<TimeSpan> delays, TimeProvider clock, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await commit();
                return;
            }
            catch (Exception e) when (e is StreamLockedException or ConcurrencyException && attempt < delays.Count)
            {
                await Task.Delay(delays[attempt], clock, ct);
            }
        }
    }
}
