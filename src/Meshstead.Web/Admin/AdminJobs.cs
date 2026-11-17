using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class AdminJobsEndpoint
{
    /// <summary>
    /// The org's jobs and their owners' names, for the admin's table (A-frame, skill wolverine-handlers-a-frame-architecture,
    /// "Compound handler for HTTP endpoints"; each element of the tuple reaches <see cref="Get"/> by its type, "Passing loaded values
    /// through the pipeline"). The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    // Idiom deviation: the jobs are not loaded with [Entity] or [All] (skill wolverine-handlers-declarative-persistence): a Job is read
    // only through JobStore (ReadPathTests.DeclarativelyGuarded), as JobGate.OwnedAsync explains.
    public static async Task<(IReadOnlyList<Job>, IReadOnlyDictionary<Guid, string>)> LoadAsync([NotBody] Person caller, IQuerySession session,
        CancellationToken ct)
    {
        var jobs = await JobStore.InOrgAsync(session, caller.OrgId, ct);
        var ownerIds = jobs.Select(j => j.Owner).Distinct().ToArray();
        var names = ownerIds.Length == 0 ? new Dictionary<Guid, string>()
            : (await session.LoadManyAsync<Person>(ct, ownerIds)).Where(p => p.OrgId == caller.OrgId).ToDictionary(p => p.Id, p => p.DisplayName);
        return (jobs, names);
    }

    /// <summary>
    /// Every job in the caller's org with its operating facts, most tokens today first: whose it is, its agent, state, schedule in
    /// words, next and last run and tokens today, and whether it can be paused. Never what the job is (<see cref="AdminJobView"/>). A
    /// pure function of what was loaded, and the clock.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/jobs")]
    public static IReadOnlyList<AdminJobRow> Get([NotBody] IReadOnlyList<Job> jobs, [NotBody] IReadOnlyDictionary<Guid, string> ownerNames,
        TimeProvider clock) =>
        AdminJobView.Of(jobs, ownerNames, clock.GetUtcNow());
}
