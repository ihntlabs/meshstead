using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Jobs;

public sealed record PutJobNotifyRequest(bool Notify);

public static class PutJobNotifyEndpoint
{
    public static Task<(ProblemDetails, Job?)> LoadAsync(Guid jobId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        JobGate.OwnedAsync(jobId, caller, session, ct);

    [WolverinePut("/api/jobs/{jobId}/notify"), EmptyResponse]
    public static Update<Job> Put(PutJobNotifyRequest req, [NotBody] Job job)
    {
        job.Notify = req.Notify;
        return Storage.Update(job);
    }
}
