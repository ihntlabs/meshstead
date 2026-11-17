using JasperFx;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Wolverine;
using Wolverine.Persistence;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Jobs;

/// <summary>
/// Claims one job (A-frame: skill wolverine-handlers-a-frame-architecture, "Compound handler with validation"). Load reads the job,
/// its org and its run's turn; it stops when the job or its org is gone; <see cref="JobRuns.Claim"/> decides, and its update is
/// version-checked against the job as loaded here, so of two claims of one job only one commits and only one <see cref="RunJob"/>
/// leaves (in the same outbox).
/// </summary>
public static class ClaimJobHandler
{
    /// <summary>
    /// The loser of a claim race is dropped: the winner did the work, or the next tick will (skill wolverine-messaging-resiliency-policies,
    /// "Per-handler configuration via Configure(HandlerChain)").
    /// </summary>
    public static void Configure(HandlerChain chain) => chain.OnException<ConcurrencyException>().Discard();

    public static async Task<(Job?, Organization?, TurnRecord?)> LoadAsync(ClaimJob claim, IDocumentSession session, CancellationToken ct)
    {
        // The tick acts for the job's owner already, and found the job by the id it holds: no owner check (JobStore.LoadAsync).
        var job = await JobStore.LoadAsync(session, claim.JobId, ct);
        if (job is null) return (null, null, null);
        var org = await session.LoadAsync<Organization>(job.OrgId, ct);
        var turn = job.Run?.TurnId is { } id ? await session.LoadAsync<TurnRecord>(id, ct) : null;
        return (job, org, turn);
    }

    public static HandlerContinuation Validate(Job? job, Organization? org) =>
        job is null || org is null ? HandlerContinuation.Stop : HandlerContinuation.Continue;

    public static (IStorageAction<Job>, OutgoingMessages) Handle(ClaimJob claim, Job job, TurnRecord? turn, TimeProvider clock) =>
        JobRuns.Claim(job, turn, clock.GetUtcNow());
}
