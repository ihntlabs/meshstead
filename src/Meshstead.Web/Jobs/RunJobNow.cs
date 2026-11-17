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
    /// <summary>The caller's own job (<see cref="JobGate.OwnedAsync"/>, or the fixed 404; 403 for a guest) and the org whose switch decides.</summary>
    public static async Task<(ProblemDetails, Job?, Organization?)> LoadAsync(Guid jobId, [NotBody] Person caller, IQuerySession session,
        CancellationToken ct)
    {
        var (problem, job) = await JobGate.OwnedAsync(jobId, caller, session, ct);
        return (problem, job, job is null ? null : await JobGate.OrgAsync(caller, session, ct));
    }

    /// <summary>
    /// <see cref="JobChanges.RunNow"/> decides, as of now and the org's switch: refused for everyone while jobs are paused, while a run is
    /// under way, and unless the job is on. A refusal is a 409 problem with its sentence as its title. Otherwise the job now holds the run.
    /// </summary>
    // Idiom deviation: Validate applies the transition, for the reason given at PauseJobEndpoint.Validate.
    public static ProblemDetails Validate([NotBody] Job job, [NotBody] Organization org, TimeProvider clock)
    {
        var (_, refusal) = JobChanges.RunNow(job, clock.GetUtcNow(), org.JobsPaused);
        return refusal is null ? WolverineContinue.NoProblems : Refusals.Conflict(refusal);
    }

    /// <summary>
    /// Stores the job with its run and sends the run, in one commit (the outbox): the claim is its own, so the tick leaves the job alone
    /// while it runs, and its schedule is not touched. 202, with the job's id and the list's location.
    /// </summary>
    [WolverinePost("/api/jobs/{jobId}/run")]
    public static (JobRunAccepted, Update<Job>, OutgoingMessages) Post([NotBody] Job job) =>
        (new JobRunAccepted(job.Id), Storage.Update(job), [new RunJob(job.Id, job.Run!.RunId)]);
}
