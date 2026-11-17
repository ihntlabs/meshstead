using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public static class AdminPauseJobEndpoint
{
    /// <summary>
    /// The job the id names in the caller's org (<see cref="JobStore.InOrgAsync(IQuerySession, Guid, Guid, CancellationToken)"/>), or the
    /// fixed 404 (<see cref="Refusals.NotFound"/>), the same bytes for an id that names nothing and for another org's job (skill
    /// wolverine-http-return-types, decision table row 1: a <c>ProblemDetails</c> first in a <c>LoadAsync</c> tuple). The caller is the
    /// caller middleware's (<c>[NotBody] Person caller</c>); the admin policy has already refused anyone else.
    /// </summary>
    // Idiom deviation: the job is not loaded with [Entity] (skill wolverine-handlers-declarative-persistence, "use [Entity]
    // aggressively"): a Job is read only through JobStore (ReadPathTests.DeclarativelyGuarded), as JobGate.OwnedAsync explains.
    public static async Task<(ProblemDetails, Job?)> LoadAsync(Guid jobId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var job = await JobStore.InOrgAsync(session, jobId, caller.OrgId, ct);
        return job is null ? (Refusals.NotFound(), null) : (WolverineContinue.NoProblems, job);
    }

    /// <summary>
    /// <see cref="JobChanges.Pause"/> decides, the one rule an owner's pause uses too, with the admin as who paused it and
    /// <see cref="JobChanges.PausedByAdmin"/> as why; a job that is not on is a 409 with its sentence. It changes the job this request
    /// loaded, and <see cref="Post"/> stores it.
    /// </summary>
    // Idiom deviation: Validate applies the transition (skill wolverine-http-fundamentals, "ProblemDetails as validation guards", says a
    // guard only guards), for the reason PauseJobEndpoint.Validate gives: the rule and its refusal sentence are one function, JobChanges.
    public static ProblemDetails Validate([NotBody] Job job, [NotBody] Person caller)
    {
        var (_, refusal) = JobChanges.Pause(job, caller.Id, JobChanges.PausedByAdmin);
        return refusal is null ? WolverineContinue.NoProblems : Refusals.Conflict(refusal);
    }

    /// <summary>
    /// An admin pauses one job of anyone's in the org; pausing only narrows, and its owner can resume it at once (decision 5). No route lets
    /// an admin resume, change, run or delete another person's job. Stored in the endpoint's one commit with its audit row (who, whose,
    /// which job; ids only) and, when the job is someone else's, the message that tells its owner (<see cref="JobPausedByAdmin"/>, through
    /// the outbox): a write that loses the job's version check (a claim, or the owner's own change, committed first) is the app's 409,
    /// with no audit row and no notice. A run under way is left as an owner's pause leaves it. 204 (skill wolverine-http-return-types,
    /// "A fixed success with no body"; skill wolverine-handlers-declarative-persistence, "Combining storage actions with other return types").
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/jobs/{jobId}/pause"), EmptyResponse]
    public static (Update<Job>, Insert<OrgAudit>, OutgoingMessages) Post([NotBody] Job job, [NotBody] Person caller, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var audit = Storage.Insert(OrgAudit.Of(job.OrgId, OrgAuditKind.JobPaused, caller.Id, now, subject: job.Owner, jobId: job.Id));
        OutgoingMessages tell = job.Owner == caller.Id ? [] : [new JobPausedByAdmin(job.Id, caller.Id, now)];
        return (Storage.Update(job), audit, tell);
    }
}
