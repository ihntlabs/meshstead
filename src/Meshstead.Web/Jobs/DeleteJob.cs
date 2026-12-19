using Marten;
using Meshstead.BrowserProfiles;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Tools.BrowserProfiles;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Jobs;

public static class DeleteJobEndpoint
{
    /// <summary>The gate (<see cref="JobGate.OwnedAsync"/>): the caller's own job, or the fixed 404.</summary>
    public static async Task<(ProblemDetails, Job?, BrowserProfile?)> LoadAsync(
        Guid jobId,
        [NotBody] Person caller,
        IQuerySession session,
        BrowserProfileStore browserProfiles,
        CancellationToken ct)
    {
        var (problem, job) = await JobGate.OwnedAsync(jobId, caller, session, ct);
        if (!ReferenceEquals(problem, WolverineContinue.NoProblems) || job is null)
            return (problem, null, null);

        var profile = await browserProfiles.FindForJobAsync(session, caller.OrgId, caller.Id, job.Id, ct);
        return (WolverineContinue.NoProblems, job, profile);
    }

    /// <summary>
    /// Deletes the job (and any scoped browser profile + sealed storage blob), in the endpoint's one commit. A run in flight is
    /// not stopped: it finishes, and when its turn ends its end finds no job and does nothing. 204.
    /// </summary>
    [WolverineDelete("/api/jobs/{jobId}"), EmptyResponse]
    public static IEnumerable<IMartenOp> Delete([NotBody] Job job, [NotBody] BrowserProfile? profile)
    {
        List<IMartenOp> ops = [MartenOps.Delete(job)];
        if (profile is not null)
            ops.AddRange(BrowserProfileStore.RemoveOps([profile]));
        return ops;
    }
}
