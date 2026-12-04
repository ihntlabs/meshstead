using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Jobs;

public sealed record PutJobDenyAndCarryOnRequest(bool? DenyAndCarryOn);

public static class PutJobDenyAndCarryOnEndpoint
{
    public static Task<(ProblemDetails, Job?)> LoadAsync(Guid jobId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        JobGate.OwnedAsync(jobId, caller, session, ct);

    public static ProblemDetails Validate(PutJobDenyAndCarryOnRequest? req, [NotBody] Job job) =>
        req?.DenyAndCarryOn is null ? Refusals.BadRequest("Say whether deny-and-carry-on mode is on.")
        : req.DenyAndCarryOn == true && job.State == JobState.Done ? Refusals.Conflict("That job has already run.")
        : WolverineContinue.NoProblems;

    [WolverinePut("/api/jobs/{jobId}/deny-and-carry-on"), EmptyResponse]
    public static Update<Job> Put(PutJobDenyAndCarryOnRequest req, [NotBody] Job job)
    {
        job.DenyAndCarryOn = req.DenyAndCarryOn!.Value;
        return Storage.Update(job);
    }
}
