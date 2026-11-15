using JasperFx;
using Marten.Exceptions;

namespace Meshstead.Turns;

/// <summary>
/// Retries a commit that lost a race, or met a database blip. A finished reply cost a model call, so a transient lock
/// conflict on the thread stream must not throw it away, and nor must a dropped connection or a timeout: Wolverine's own
/// retry would run the whole step again, model call and all. Retried: a lock that was taken, a version that moved, a
/// stream two writes both started (a standing rule made by two presses at once, Task 19), and a transient database fault
/// (<see cref="DatabaseFaults"/>). Every other failure, and any of these once the delays run out, is rethrown as it was.
/// A stream started inside a retried write must have a deterministic, idempotent id
/// (one the retry derives again and finds already started), never a fresh one per attempt.
/// <para>
/// A blip can come after the commit landed and before its answer did (rare: it must fall between COMMIT and its reply).
/// The retry then runs the write again on what it reads under the lock. A write guarded on the turn's step, call or status
/// (a reply, a decision, a result, a failure) finds itself already done and writes nothing, and says so: the caller then
/// announces nothing (no reply or "finished" notice; the page shows it on its next load). A claim that landed is read as
/// the turn already running, so it schedules a spare backstop and no "started" notice. A person's approval decision
/// (Grant, Deny) finds its card gone and answers 404 for a decision that was recorded. A renewal that leaves the guard as
/// it was (a step's retry, the watchdog's next look) lands twice and schedules a spare message; the same guards make it a
/// no-op, except that a spare retry of a failing step may call the model once more. Unverified: the messages of a commit
/// that landed this way were stored, but not sent on at once, so they may wait for Wolverine's recovery of stored envelopes.
/// The retries also make an approval decision during an outage take up to the delays longer before it fails.
/// </para>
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
    /// Runs <paramref name="commit"/>; after a lock conflict or a database blip waits the next delay and runs it again.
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
            catch (Exception e) when ((e is StreamLockedException or ConcurrencyException or ExistingStreamIdCollisionException || DatabaseFaults.IsTransient(e))
                                      && attempt < delays.Count)
            {
                await Task.Delay(delays[attempt], clock, ct);
            }
        }
    }
}
