using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Jobs;

public sealed record PutJobCodeShipRequest(bool? AllowCodeShip);

public static class PutJobCodeShipEndpoint
{
    public static Task<(ProblemDetails, Job?)> LoadAsync(Guid jobId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        JobGate.OwnedAsync(jobId, caller, session, ct);

    public static ProblemDetails Validate(PutJobCodeShipRequest? req, [NotBody] Job job) =>
        req?.AllowCodeShip is null ? Refusals.BadRequest("Say whether unattended code-ship is allowed.")
        : req.AllowCodeShip == true && job.State == JobState.Done ? Refusals.Conflict("That job has already run.")
        : req.AllowCodeShip == true && job.Arrival?.Source == JobArrivalSource.Webhook ? Refusals.BadRequest("Webhook-triggered jobs cannot enable code-ship.")
        : WolverineContinue.NoProblems;

    [WolverinePut("/api/jobs/{jobId}/code-ship"), EmptyResponse]
    public static Update<Job> Put(PutJobCodeShipRequest req, [NotBody] Job job)
    {
        job.AllowCodeShip = req.AllowCodeShip!.Value;
        return Storage.Update(job);
    }
}
