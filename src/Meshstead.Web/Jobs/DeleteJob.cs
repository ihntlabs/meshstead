using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Jobs;

public static class DeleteJobEndpoint
{
    /// <summary>The gate (<see cref="JobGate.OwnedAsync"/>): the caller's own job, or the fixed 404 (403 for a guest).</summary>
    public static Task<(ProblemDetails, Job?)> LoadAsync(Guid jobId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        JobGate.OwnedAsync(jobId, caller, session, ct);

    /// <summary>
    /// Deletes the job, in the endpoint's one commit. A run in flight is not stopped: it finishes, and when its turn ends its end finds
    /// no job and does nothing. 204.
    /// </summary>
    [WolverineDelete("/api/jobs/{jobId}"), EmptyResponse]
    public static Delete<Job> Delete([NotBody] Job job) => Storage.Delete(job);
}
