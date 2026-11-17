using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Jobs;

public static class ResumeJobEndpoint
{
    /// <summary>The gate (<see cref="JobGate.OwnedAsync"/>): the caller's own job, or the fixed 404 (403 for a guest).</summary>
    public static Task<(ProblemDetails, Job?)> LoadAsync(Guid jobId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        JobGate.OwnedAsync(jobId, caller, session, ct);

    /// <summary>
    /// <see cref="JobChanges.Resume"/> decides, from the clock: the next run is the first one strictly after now, and a paused one-shot
    /// whose time has passed is refused with the sentence that says so. A refusal is a 409 problem with that sentence as its title.
    /// </summary>
    // Idiom deviation: Validate applies the transition, for the reason given at PauseJobEndpoint.Validate.
    public static ProblemDetails Validate([NotBody] Job job, TimeProvider clock)
    {
        var (_, refusal) = JobChanges.Resume(job, clock.GetUtcNow());
        return refusal is null ? WolverineContinue.NoProblems : Refusals.Conflict(refusal);
    }

    /// <summary>Stores the resumed job in the endpoint's one commit. 204.</summary>
    [WolverinePost("/api/jobs/{jobId}/resume"), EmptyResponse]
    public static Update<Job> Post([NotBody] Job job) => Storage.Update(job);
}
