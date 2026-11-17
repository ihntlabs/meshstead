using JasperFx;
using Marten;
using Meshstead.Rooms;
using Wolverine;
using Wolverine.Persistence;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Jobs;

/// <summary>
/// A job's turn ended (scheduling design §4 step 4; A-frame). Acted on only while the turn is the job's current run's: a late end of
/// an old run, or one for a job that has since been deleted, changes nothing. <see cref="JobRuns.End"/> fills the last run, lets go of
/// the job, and counts the turn's tokens toward the day; a spent one-shot is done.
/// </summary>
public static class JobRunEndedHandler
{
    /// <summary>
    /// A version check lost to a claim's lease move or a person's pause is retried, from the top: the end must not be lost while its
    /// run is still the job's (skill wolverine-messaging-resiliency-policies). If it were, the lease would close the run later.
    /// </summary>
    public static void Configure(HandlerChain chain) => chain.OnException<ConcurrencyException>().RetryTimes(3);

    public static async Task<(Job?, TurnRecord?)> LoadAsync(JobRunEnded ended, IDocumentSession session, CancellationToken ct)
    {
        // Acts for the job's owner already, by the id the turn stored: no owner check (JobStore.LoadAsync).
        var job = await JobStore.LoadAsync(session, ended.JobId, ct);
        var turn = job is null ? null : await session.LoadAsync<TurnRecord>(ended.TurnId, ct);
        return (job, turn);
    }

    public static HandlerContinuation Validate(JobRunEnded ended, Job? job) =>
        job?.Run?.TurnId == ended.TurnId ? HandlerContinuation.Continue : HandlerContinuation.Stop;

    public static Update<Job> Handle(JobRunEnded ended, Job job, TurnRecord? turn, TimeProvider clock) =>
        Storage.Update(JobRuns.End(job, ended.Ending, turn, ended.MessageId, clock.GetUtcNow()));
}
