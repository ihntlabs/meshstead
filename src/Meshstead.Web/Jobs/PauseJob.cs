using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Jobs;

public static class PauseJobEndpoint
{
    /// <summary>What the job says about why it is off, when its owner turned it off here.</summary>
    public const string Why = "Paused on the Jobs page.";

    /// <summary>The gate (<see cref="JobGate.OwnedAsync"/>): the caller's own job, or the fixed 404.</summary>
    public static Task<(ProblemDetails, Job?)> LoadAsync(Guid jobId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        JobGate.OwnedAsync(jobId, caller, session, ct);

    /// <summary>
    /// Pure guard via <see cref="JobChanges.WhyNotPause"/>: a refusal is a 409 problem with its own sentence.
    /// </summary>
    public static ProblemDetails Validate([NotBody] Job job) =>
        JobChanges.WhyNotPause(job) is { } refusal ? Refusals.Conflict(refusal) : WolverineContinue.NoProblems;

    /// <summary>Applies the pause and stores the job in the endpoint's one commit (version-checked: a tick that claimed it meanwhile makes this a 409). 204.</summary>
    [WolverinePost("/api/jobs/{jobId}/pause"), EmptyResponse]
    public static Update<Job> Post([NotBody] Job job, [NotBody] Person caller) =>
        Storage.Update(JobChanges.ApplyPause(job, caller.Id, Why));
}
