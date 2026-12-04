using JasperFx;
using Marten;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Jobs;

/// <summary>
/// Handles <see cref="ArrivalCheckDone"/> on the <c>jobs</c> queue (A-frame compound handler: <see cref="LoadAsync"/> ->
/// <see cref="Validate"/> -> <see cref="Handle"/>). Updates the job's arrival cursor/seen keys and wakes or silently closes the run.
/// </summary>
public static class ArrivalCheckDoneHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<ConcurrencyException>().OrInner<ConcurrencyException>()
            .Or<DocumentAlreadyExistsException>().OrInner<DocumentAlreadyExistsException>()
            .RetryTimes(3);

    public static async Task<(Job?, JobScene?)> LoadAsync(ArrivalCheckDone done, IDocumentSession session, CancellationToken ct)
    {
        var job = await JobStore.LoadAsync(session, done.JobId, ct);
        if (job?.Run is not { TurnId: null, SeenDigest: null } run || run.RunId != done.RunId) return (null, null);
        var sites = done.Source is { } site ? new List<string> { JobChecks.Host(site) } : [];
        return (job, await JobScene.LoadAsync(session, job, ct, sites));
    }

    public static HandlerContinuation Validate(Job? job) => job is null ? HandlerContinuation.Stop : HandlerContinuation.Continue;

    public static (IEnumerable<IMartenOp>, OutgoingMessages) Handle(ArrivalCheckDone done, Job job, JobScene scene, TimeProvider clock) =>
        JobRuns.ArrivalChecked(job, done, scene, clock.GetUtcNow());
}
