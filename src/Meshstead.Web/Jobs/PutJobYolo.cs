using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Jobs;

public sealed record PutJobYoloRequest(bool? Yolo);

public static class PutJobYoloEndpoint
{
    public static Task<(ProblemDetails, Job?)> LoadAsync(Guid jobId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        JobGate.OwnedAsync(jobId, caller, session, ct);

    public static ProblemDetails Validate(PutJobYoloRequest? req, [NotBody] Job job) =>
        req?.Yolo is null ? Refusals.BadRequest("Say whether yolo mode is on.")
        : req.Yolo == true && !job.MayEnableYolo ? Refusals.BadRequest("Webhook-triggered jobs cannot enable auto-approve.")
        : req.Yolo == true && job.State == JobState.Done ? Refusals.Conflict("That job has already run.")
        : WolverineContinue.NoProblems;

    [WolverinePut("/api/jobs/{jobId}/yolo"), EmptyResponse]
    public static Update<Job> Put(PutJobYoloRequest req, [NotBody] Job job)
    {
        job.Yolo = req.Yolo!.Value;
        return Storage.Update(job);
    }
}
