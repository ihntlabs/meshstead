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
    public static async Task<OutgoingMessages> Handle(JobsTick tick, IQuerySession session, TimeProvider clock, ILogger<JobsTick> logger,
        CancellationToken ct)
    {
        // A handler that never returns stops the schedule until it does (SkipWhileRunning's XML docs), so the read is bounded. A read
        // past it throws, is logged by the agent, and the next minute's tick runs.
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(JobLimits.CheckTimeout);

        var now = clock.GetUtcNow();
        var paused = await session.Query<Organization>().Where(o => o.JobsPaused).Select(o => o.Id).ToListAsync(bounded.Token);
        var due = await JobStore.DueAsync(session, now, paused, JobLimits.TickBatch, bounded.Token);
        if (due.Count > 0) logger.LogInformation("Jobs tick {Occurrence}: {Count} job(s) to claim.", tick.Occurrence, due.Count);

        var claims = new OutgoingMessages();
        foreach (var job in due) claims.Add(new ClaimJob(job.Id));
        return claims;
    }
}
