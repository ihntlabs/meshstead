using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Jobs;

public static class ResumeJobEndpoint
{
    /// <summary>The gate (<see cref="JobGate.OwnedAsync"/>): the caller's own job, or the fixed 404.</summary>
    public static Task<(ProblemDetails, Job?)> LoadAsync(Guid jobId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        JobGate.OwnedAsync(jobId, caller, session, ct);

    /// <summary>
    /// Pure guard via <see cref="JobChanges.WhyNotResume(Job, DateTimeOffset)"/>: a paused one-shot whose time has passed is refused with a 409 problem.
    /// </summary>
    public static ProblemDetails Validate([NotBody] Job job, TimeProvider clock) =>
        JobChanges.WhyNotResume(job, clock.GetUtcNow()) is { } refusal ? Refusals.Conflict(refusal) : WolverineContinue.NoProblems;

    /// <summary>Applies the resume and stores the job in the endpoint's one commit. 204.</summary>
    [WolverinePost("/api/jobs/{jobId}/resume"), EmptyResponse]
    public static Update<Job> Post([NotBody] Job job, TimeProvider clock) =>
        Storage.Update(JobChanges.ApplyResume(job, clock.GetUtcNow()));
}
