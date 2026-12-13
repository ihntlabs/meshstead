using Marten;
using Meshstead.MailCalendar;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.MailCalendar;

public static class CancelMailCalConfigRequestEndpoint
{
    public const string AlreadyResolvedTitle = "This mail/calendar setup request has already been resolved.";

    public static Task<(ProblemDetails, MailCalConfigActionScene?)> LoadAsync(
        Guid threadId,
        Guid requestId,
        [NotBody] Person caller,
        IQuerySession session,
        MailCalConfigRequestStore configStore,
        IOrgSnapshotSource snapshots,
        CancellationToken ct) =>
        MailCalConfigRequestLoading.LoadActionAsync(threadId, requestId, caller, session, configStore, snapshots, ct);

    public static ProblemDetails Validate([NotBody] MailCalConfigActionScene scene)
    {
        if (!scene.CanCancel)
            return Refusals.Forbidden();
        if (scene.Archived)
            return Refusals.Conflict(RoomAccess.ArchivedTitle);
        if (scene.Request.Status != MailCalConfigRequestStatus.Pending)
            return Refusals.Conflict(AlreadyResolvedTitle);
        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/threads/{threadId}/mail-cal-config-requests/{requestId}/cancel"), EmptyResponse]
    public static OutgoingMessages Post(
        Guid threadId,
        Guid requestId,
        [NotBody] Person caller,
        [NotBody] MailCalConfigActionScene scene,
        IDocumentSession session,
        TimeProvider clock)
    {
        var req = scene.Request;
        req.Status = MailCalConfigRequestStatus.Cancelled;
        req.CancelledAt = clock.GetUtcNow();
        req.DecidedBy = caller.Id;
        MailCalConfigRequestStore.StageUpdate(session, req);

        return [new MailCalConfigRequestUpdated(req.Id, req.ThreadId)];
    }
}
