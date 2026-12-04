using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Vault;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Vault;

public static class CancelVaultRequestEndpoint
{
    public static Task<(ProblemDetails, VaultActionScene?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        IQuerySession session,
        VaultRequestStore vaultStore,
        IOrgSnapshotSource snapshots,
        CancellationToken ct) =>
        VaultRequestLoading.LoadActionAsync(id, caller, session, vaultStore, snapshots, ct);

    public static ProblemDetails Validate([NotBody] VaultActionScene scene)
    {
        if (!scene.CanCancel)
            return Refusals.Forbidden();
        if (scene.Archived)
            return Refusals.Conflict(RoomAccess.ArchivedTitle);
        if (scene.Request.Status != VaultRequestStatus.Pending)
            return Refusals.Conflict(SubmitVaultRequestEndpoint.AlreadyResolvedTitle);
        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/vault-requests/{id}/cancel")]
    public static (VaultRequestView, OutgoingMessages) Post(
        Guid id,
        [NotBody] Person caller,
        [NotBody] VaultActionScene scene,
        IDocumentSession session,
        TimeProvider clock)
    {
        var req = scene.Request;
        req.Status = VaultRequestStatus.Cancelled;
        req.CancelledAt = clock.GetUtcNow();
        req.DecidedBy = caller.Id;
        VaultRequestStore.StageUpdate(session, req);

        var cascade = new OutgoingMessages { new VaultRequestUpdated(req.Id, req.ThreadId) };
        return (VaultRequestView.Of(req, scene.TargetPersonName, canSubmit: false, canCancel: false), cascade);
    }
}
