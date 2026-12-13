using Marten;
using Meshstead.Config;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Tools.Admin;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class CancelAdminConfigRequestEndpoint
{
    public const string AlreadyResolvedTitle = "This configuration request has already been resolved.";

    public static Task<(ProblemDetails, AdminConfigActionScene?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        IQuerySession session,
        AdminConfigRequestStore configStore,
        IOrgSnapshotSource snapshots,
        CancellationToken ct) =>
        AdminConfigRequestLoading.LoadActionAsync(id, caller, session, configStore, snapshots, ct);

    public static ProblemDetails Validate([NotBody] AdminConfigActionScene scene)
    {
        if (!scene.CanCancel)
            return Refusals.Forbidden();
        if (scene.Archived)
            return Refusals.Conflict(RoomAccess.ArchivedTitle);
        if (scene.Request.Status != AdminConfigRequestStatus.Pending)
            return Refusals.Conflict(AlreadyResolvedTitle);
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/config-requests/{id}/cancel"), EmptyResponse]
    public static OutgoingMessages Post(
        Guid id,
        [NotBody] Person caller,
        [NotBody] AdminConfigActionScene scene,
        IDocumentSession session,
        TimeProvider clock)
    {
        var req = scene.Request;
        req.Status = AdminConfigRequestStatus.Cancelled;
        req.CancelledAt = clock.GetUtcNow();
        req.DecidedBy = caller.Id;
        AdminConfigRequestStore.StageUpdate(session, req);

        return [new AdminConfigRequestUpdated(req.Id, req.ThreadId)];
    }
}
