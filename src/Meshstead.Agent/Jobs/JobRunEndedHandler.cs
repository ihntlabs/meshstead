using JasperFx;
using Marten;
using Meshstead.Rooms;
using Wolverine;
using Wolverine.Marten;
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
    /// run is still the job's (skill wolverine-messaging-resiliency-policies). If it were, the lease would close the run later. Likewise
    /// an outage, or the room naming a new Briefs chat, written first by another run's end (a version taken, or a row inserted first):
    /// the retry finds what won and joins it, so one notice is posted (Task 6). The typed filters match the exception itself or one nested
    /// in it, an AggregateException's included (skill critterstack-troubleshooting-concurrency, "Wolverine error policies for the family").
    /// An end that writes the outage holds its Briefs chat's lock, so those two outage arms are only reached by an end whose room names no
    /// live chat; they are kept for that case, which no test drives.
    /// </summary>
    public static void Configure(HandlerChain chain) =>
        chain.OnException<ConcurrencyException>().OrInner<ConcurrencyException>()
            .Or<DocumentAlreadyExistsException>().OrInner<DocumentAlreadyExistsException>()
            .RetryTimes(3);

    // Acts for the job's owner already, by the id the turn stored: no owner check (JobStore.LoadAsync). The job is read by hand, as
    // every read of a job is (ReadPathTests.DeclarativelyGuarded); the turn is the message's own id, so Wolverine loads it. Only the run's
    // own end goes on (Validate), and only for it is the job's world read and its Briefs chat locked, since the end may post a notice.
    public static async Task<(Job?, JobScene?)> LoadAsync(JobRunEnded ended, IDocumentSession session, CancellationToken ct)
    {
        var job = await JobStore.LoadAsync(session, ended.JobId, ct);
        var scene = job?.Run?.TurnId == ended.TurnId ? await JobScene.LoadAsync(session, job!, ct) : null;
        return (job, scene);
    }

    public static HandlerContinuation Validate(JobRunEnded ended, Job? job) =>
        job?.Run?.TurnId == ended.TurnId ? HandlerContinuation.Continue : HandlerContinuation.Stop;

    public static (Update<Job>, IEnumerable<IMartenOp>, OutgoingMessages) Handle(JobRunEnded ended, Job job, JobScene scene,
        [Entity(nameof(JobRunEnded.TurnId), Required = false)] TurnRecord? turn, TimeProvider clock)
    {
        var (ops, notices) = JobRuns.End(job, ended.Ending, turn, ended.MessageId, scene, clock.GetUtcNow());
        return (Storage.Update(job), ops, notices);
    }
}
