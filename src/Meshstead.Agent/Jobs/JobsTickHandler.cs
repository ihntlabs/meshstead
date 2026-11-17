using Marten;
using Meshstead.Orgs;
using Microsoft.Extensions.Logging;
using Wolverine;

namespace Meshstead.Jobs;

/// <summary>
/// The minute's sweep (scheduling design §1, §4 step 1). The <c>jobs-tick</c> schedule runs it on Wolverine's timer agent, skipping
/// an occurrence that comes due while one is still running (<c>SkipWhileRunning</c>, which invokes it inline). It only reads: one
/// <see cref="ClaimJob"/> per job that is due or whose run's lease has lapsed, leaving out every org whose jobs are paused, at most
/// <see cref="JobLimits.TickBatch"/>, oldest next run first. Each claim is its own commit, so one job's conflict holds up no other.
/// </summary>
public static class JobsTickHandler
{
    /// <summary>
    /// The two reads (A-frame: skill wolverine-handlers-a-frame-architecture, "Compound handler with validation"): the paused orgs, and
    /// what is due outside them (<see cref="JobStore.DueAsync"/>, which holds the rule).
    /// </summary>
    public static async Task<IReadOnlyList<Job>> LoadAsync(JobsTick tick, IQuerySession session, TimeProvider clock, ILogger<JobsTick> logger,
        CancellationToken ct)
    {
        // A handler that never returns stops the schedule until it does (SkipWhileRunning's XML docs), so the reads are bounded. A read
        // past it throws, is logged by the agent, and the next minute's tick runs.
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(JobLimits.CheckTimeout);

        var now = clock.GetUtcNow();
        var paused = await session.Query<Organization>().Where(o => o.JobsPaused).Select(o => o.Id).ToListAsync(bounded.Token);
        var due = await JobStore.DueAsync(session, now, paused, JobLimits.TickBatch, bounded.Token);
        if (due.Count > 0) logger.LogInformation("Jobs tick {Occurrence}: {Count} job(s) to claim.", tick.Occurrence, due.Count);
        return due;
    }

    /// <summary>One claim per job found: each is its own commit, so one job's conflict holds up no other.</summary>
    public static OutgoingMessages Handle(JobsTick tick, IReadOnlyList<Job> due)
    {
        var claims = new OutgoingMessages();
        foreach (var job in due) claims.Add(new ClaimJob(job.Id));
        return claims;
    }
}
