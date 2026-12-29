using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Jobs;

/// <summary>The 202 for a run asked for: the job it is for, and (from <see cref="AcceptResponse"/>) where its result will show.</summary>
public sealed record JobRunAccepted(Guid JobId) : AcceptResponse("/api/jobs");

public static class RunJobNowEndpoint
{
    /// <summary>The caller's own job (<see cref="JobGate.OwnedAsync"/>, or the fixed 404) and the org whose switch decides.</summary>
    public static async Task<(ProblemDetails, Job?, Organization?)> LoadAsync(Guid jobId, [NotBody] Person caller, IQuerySession session,
        CancellationToken ct)
    {
        var (problem, job) = await JobGate.OwnedAsync(jobId, caller, session, ct);
        return (problem, job, job is null ? null : await JobGate.OrgAsync(caller, session, ct));
    }

    /// <summary>
    /// Pure guard via <see cref="JobChanges.WhyNotRunNow"/>: refused while jobs are paused, while a run is under way, or unless the job is on.
    /// </summary>
    public static ProblemDetails Validate([NotBody] Job job, [NotBody] Organization org) =>
        JobChanges.WhyNotRunNow(job, org.JobsPaused) is { } refusal ? Refusals.Conflict(refusal) : WolverineContinue.NoProblems;

    /// <summary>
    /// Claims the run, stores the job, and sends the run in one commit (the outbox): the claim is its own, so the tick leaves the job alone
    /// while it runs, and its schedule is not touched. 202, with the job's id and the list's location.
    /// </summary>
    [WolverinePost("/api/jobs/{jobId}/run")]
    public static (JobRunAccepted, Update<Job>, OutgoingMessages) Post([NotBody] Job job, TimeProvider clock)
    {
        JobChanges.ApplyRunNow(job, clock.GetUtcNow());
        return (new JobRunAccepted(job.Id), Storage.Update(job), [new RunJob(job.Id, job.Run!.RunId)]);
    }
}
