using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Jobs;

/// <summary>
/// Who may ask about a job, for every route of the Jobs page. A job is its owner's alone, so there is one reader for a person's request
/// (<see cref="JobStore.OwnedAsync"/>) and one answer for everything else: another member's job, an admin's view of a member's, another
/// org's and an id that is not there are all <see cref="Refusals.NotFound"/>, the same bytes, so the answer never says that a job
/// exists. A guest has no jobs (a job whose owner became one is paused by its next run), so they get <see cref="Refusals.Forbidden"/>
/// before anything is read.
/// <para>
/// An admin's routes for jobs are <c>Web/Admin/AdminJobs.cs</c> (the table, with each job's id) and <c>Web/Admin/AdminPauseJob.cs</c>
/// (pause only). The owner's routes here stay the owner's alone whatever id they are given, one read off the admin's table included.
/// </para>
/// </summary>
public static class JobGate
{
    /// <summary>
    /// The refusal for a caller who may not use the Jobs page at all (a guest), or <see cref="WolverineContinue.NoProblems"/>. The
    /// caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static ProblemDetails ForCaller(Person caller) =>
        caller.Role == OrgRole.Guest ? Refusals.Forbidden() : WolverineContinue.NoProblems;

    /// <summary>
    /// The caller's own job and the refusal that goes with it (skill wolverine-http-return-types, decision table row 1: a
    /// <c>ProblemDetails</c> as the first item of a <c>LoadAsync</c> tuple). The job is read through <see cref="JobStore"/> alone,
    /// never with <c>[Entity]</c> (<c>ReadPathTests.DeclarativelyGuarded</c>).
    /// </summary>
    // Idiom deviation: the job is not loaded with [Entity] (skill wolverine-handlers-declarative-persistence, "use [Entity]
    // aggressively"): a Job is read only through JobStore, which applies the owner and the org (house rule, ReadPathTests), so the
    // store's gate inside LoadAsync is the shape, its verdict the ProblemDetails first (as DeleteSkillEndpoint does for a skill).
    public static async Task<(ProblemDetails, Job?)> OwnedAsync(Guid jobId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var refused = ForCaller(caller);
        if (!ReferenceEquals(refused, WolverineContinue.NoProblems)) return (refused, null);

        var job = await JobStore.OwnedAsync(session, jobId, caller.Id, caller.OrgId, ct);
        return job is null ? (Refusals.NotFound(), null) : (WolverineContinue.NoProblems, job);
    }

    /// <summary>
    /// The caller's org, whose switch (<see cref="Organization.JobsPaused"/>) decides whether a job may be run. It always exists for a
    /// signed-in caller; were it gone, the request fails (a 500), as <c>PutRoomSettingsEndpoint</c>'s always has.
    /// </summary>
    public static async Task<Organization> OrgAsync(Person caller, IQuerySession session, CancellationToken ct) =>
        await session.LoadAsync<Organization>(caller.OrgId, ct)
        ?? throw new InvalidOperationException("The caller's org does not exist.");
}
