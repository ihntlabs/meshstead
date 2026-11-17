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

    /// <summary>The gate (<see cref="JobGate.OwnedAsync"/>): the caller's own job, or the fixed 404 (403 for a guest).</summary>
    public static Task<(ProblemDetails, Job?)> LoadAsync(Guid jobId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        JobGate.OwnedAsync(jobId, caller, session, ct);

    /// <summary>
    /// <see cref="JobChanges.Pause"/> decides, and a refusal is a 409 problem with its own sentence. It changes the job it is given (the
    /// one this request loaded, which nothing else holds), and <see cref="Post"/> stores it.
    /// </summary>
    // Idiom deviation: Validate applies the transition (skill wolverine-http-fundamentals, "ProblemDetails as validation guards", says a
    // guard only guards). The rule and its refusal sentence are one function, JobChanges, which the agent's tool shares: a refusal can
    // only come from Validate, so splitting it would need a second copy of the rule to check on a copy of the job.
    public static ProblemDetails Validate([NotBody] Job job, [NotBody] Person caller)
    {
        var (_, refusal) = JobChanges.Pause(job, caller.Id, Why);
        return refusal is null ? WolverineContinue.NoProblems : Refusals.Conflict(refusal);
    }

    /// <summary>Stores the paused job in the endpoint's one commit (version-checked: a tick that claimed it meanwhile makes this a 409). 204.</summary>
    [WolverinePost("/api/jobs/{jobId}/pause"), EmptyResponse]
    public static Update<Job> Post([NotBody] Job job) => Storage.Update(job);
}
