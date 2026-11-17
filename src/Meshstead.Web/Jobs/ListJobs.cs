using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Jobs;

public static class ListJobsEndpoint
{
    /// <summary>
    /// The caller's own jobs and their org (A-frame, skill wolverine-handlers-a-frame-architecture, "Compound handler for HTTP
    /// endpoints"). A guest has no jobs: the fixed 403 problem body, before anything is read. The jobs come through
    /// <see cref="JobStore.MineAsync"/>, the only reader. The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static async Task<(ProblemDetails, IReadOnlyList<Job>, Organization?)> LoadAsync([NotBody] Person caller, IQuerySession session,
        CancellationToken ct)
    {
        var refused = JobGate.ForCaller(caller);
        if (!ReferenceEquals(refused, WolverineContinue.NoProblems)) return (refused, [], null);

        return (refused, await JobStore.MineAsync(session, caller.Id, caller.OrgId, ct), await JobGate.OrgAsync(caller, session, ct));
    }

    /// <summary>
    /// The caller's jobs by name, each as the page shows it (<see cref="JobRowView"/>: never the script), with the org's switch and the
    /// day's token budget. A pure function of what was loaded, and the clock.
    /// </summary>
    [WolverineGet("/api/jobs")]
    public static JobRows Get([NotBody] IReadOnlyList<Job> jobs, [NotBody] Organization org, JobSettings settings, TimeProvider clock) =>
        JobRowView.Of(jobs, org.JobsPaused, settings.DailyTokens, clock.GetUtcNow());
}
