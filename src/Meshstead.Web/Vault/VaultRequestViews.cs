using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Vault;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Vault;

public sealed record VaultRequestView(
    Guid Id,
    Guid ThreadId,
    Guid TurnId,
    string Agent,
    Guid TargetPersonId,
    string TargetPersonName,
    string ServiceName,
    string? Description,
    IReadOnlyList<string> AllowedOrigins,
    IReadOnlyList<string> Fields,
    string SecretName,
    string Status,
    bool CanSubmit,
    bool CanCancel,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SubmittedAt,
    DateTimeOffset? CancelledAt)
{
    public static VaultRequestView Of(VaultRequest r, string targetPersonName, bool canSubmit, bool canCancel) => new(
        r.Id,
        r.ThreadId,
        r.TurnId,
        r.Agent,
        r.TargetPersonId,
        targetPersonName,
        r.ServiceName,
        r.Description,
        r.AllowedOrigins,
        r.Fields,
        r.SecretName,
        VaultRequestRules.ToWireStatus(r.Status),
        canSubmit,
        canCancel,
        r.CreatedAt,
        r.SubmittedAt,
        r.CancelledAt);
}

public sealed record VaultActionScene(
    VaultRequest Request,
    ConversationThread Thread,
    Room Room,
    string TargetPersonName,
    bool CanSubmit,
    bool CanCancel,
    bool Archived);

internal static class VaultRequestLoading
{
    public static async Task<(ProblemDetails, VaultActionScene?)> LoadActionAsync(
        Guid id,
        Person caller,
        IQuerySession session,
        VaultRequestStore vaultStore,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var request = await vaultStore.FindByIdAsync(session, id, ct);
        if (request is null)
            return (Refusals.NotFound(), null);

        var found = await session.MemberThreadAsync(request.ThreadId, caller, ct);
        if (found is not { } pair)
            return (Refusals.NotFound(), null);

        var org = await snapshots.GetAsync(new OrgId(pair.Room.OrgId), ct);
        var viewer = new PersonId(caller.Id);
        var roomId = new RoomId(pair.Room.Id);
        if (!ApprovalAuthority.CanSeeVaultRequest(viewer, request, roomId, org))
            return (Refusals.NotFound(), null);

        var (canSubmit, canCancel) = ApprovalAuthority.ForVaultRequestRole(viewer, request, roomId, org);
        var targetName = (await session.LoadAsync<Person>(request.TargetPersonId, ct))?.DisplayName ?? "Someone";
        return (WolverineContinue.NoProblems, new VaultActionScene(
            request,
            pair.Thread,
            pair.Room,
            targetName,
            canSubmit,
            canCancel,
            pair.Room.Archived));
    }
}
