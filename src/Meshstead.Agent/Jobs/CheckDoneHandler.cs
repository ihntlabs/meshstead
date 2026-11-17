using JasperFx;
using Marten;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Jobs;

/// <summary>
/// A run's check is done (scheduling design §4 step 2, §5; A-frame, skill wolverine-handlers-a-frame-architecture, "Compound handler
/// with validation"). Load reads the job and acts only on its current run's check that has not been answered yet: a late or redelivered
/// answer, one for a run that has ended (its lease closed it), or one for a deleted job changes nothing. It then reads the job's world and
/// locks its Briefs chat (<see cref="JobScene.LoadAsync"/>, with the outages of the sites the check reads), since the answer may post.
/// <see cref="JobRuns.Checked"/> decides; its writes commit with the job's version, so one answer is acted on once.
/// </summary>
public static class CheckDoneHandler
{
    /// <summary>
    /// A version check lost to a person's pause or a claim's lease move, or an outage written first by another run (a version taken, or a
    /// row inserted first), is retried from the top: the retry finds what won and decides again (skill wolverine-messaging-resiliency-policies,
    /// "Per-handler configuration via Configure(HandlerChain)"; critterstack-troubleshooting-concurrency, "Wolverine error policies for the
    /// family"), as a run's end is.
    /// </summary>
    public static void Configure(HandlerChain chain) =>
        chain.OnException<ConcurrencyException>().OrInner<ConcurrencyException>()
            .Or<DocumentAlreadyExistsException>().OrInner<DocumentAlreadyExistsException>()
            .RetryTimes(3);

    public static async Task<(Job?, JobScene?)> LoadAsync(CheckDone done, IDocumentSession session, CancellationToken ct)
    {
        // Acts for the job's owner already, by the id the run holds: no owner check (JobStore.LoadAsync). Only the current run's check,
        // before its answer was kept (no seen digest) and before its trigger was posted (no turn), goes on.
        var job = await JobStore.LoadAsync(session, done.JobId, ct);
        if (job?.Run is not { TurnId: null, SeenDigest: null } run || run.RunId != done.RunId) return (null, null);
        // Idiom deviation: the job's scene names its chat and outages from the loaded job (JobScene.LoadAsync's own deviations), so no
        // attribute can load it.
        var sites = (job.Check?.Fetch ?? []).Select(JobChecks.Host).Concat(done.Source is { } site ? [site] : []).ToList();
        return (job, await JobScene.LoadAsync(session, job, ct, sites));
    }

    public static HandlerContinuation Validate(Job? job) => job is null ? HandlerContinuation.Stop : HandlerContinuation.Continue;

    public static (IEnumerable<IMartenOp>, OutgoingMessages) Handle(CheckDone done, Job job, JobScene scene, TimeProvider clock) =>
        JobRuns.Checked(job, done, scene, clock.GetUtcNow());
}
