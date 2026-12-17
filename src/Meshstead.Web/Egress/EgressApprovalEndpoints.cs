using Marten;
using Meshstead.Addressing;
using Meshstead.Egress;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Egress;

public static class ListEgressApprovalsEndpoint
{
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(
        Guid threadId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    [WolverineGet("/api/threads/{threadId}/egress-approvals")]
    public static async Task<IReadOnlyList<EgressApprovalRequestView>> Get(
        Guid threadId,
        [NotBody] Person caller,
        [NotBody] ConversationThread thread,
        IQuerySession session,
        EgressApprovalRequestStore store,
        CancellationToken ct)
    {
        var requests = await store.ListForThreadAsync(session, caller.OrgId, thread.Id, ct);
        var canDecide = caller.Role == OrgRole.Admin;
        return [.. requests.Select(r => EgressApprovalRequestView.Of(r, canDecide))];
    }
}

public sealed record DecideEgressApprovalRequest(string? Decision);

public static class DecideEgressApprovalEndpoint
{
    public sealed record Scene(EgressApprovalRequest Request, Room Room, bool CanDecide, bool Archived);

    public static async Task<(ProblemDetails, Scene?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        IQuerySession session,
        EgressApprovalRequestStore store,
        CancellationToken ct)
    {
        var req = await store.FindByIdAsync(session, id, ct);
        if (req is null || req.OrgId != caller.OrgId)
            return (Refusals.NotFound(), null);

        var room = await session.MemberRoomAsync(req.RoomId, caller, ct);
        if (room is null)
            return (Refusals.NotFound(), null);

        return (
            WolverineContinue.NoProblems,
            new Scene(req, room, CanDecide: caller.Role == OrgRole.Admin, Archived: room.ArchivedAt is not null));
    }

    public static ProblemDetails Validate(
        DecideEgressApprovalRequest? body,
        [NotBody] Scene scene)
    {
        if (!scene.CanDecide)
            return Refusals.Forbidden();
        if (scene.Archived)
            return Refusals.Conflict(RoomAccess.ArchivedTitle);
        if (scene.Request.Status != EgressApprovalStatus.Pending)
            return Refusals.Conflict("This outbound access request has already been decided.");

        var decision = body?.Decision?.Trim().ToLowerInvariant();
        if (decision is not ("once" or "workspace" or "deny"))
            return Refusals.BadRequest("Decision must be once, workspace, or deny.");

        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/egress-approvals/{id}/decide")]
    public static async Task<(EgressApprovalRequestView, OutgoingMessages)> Post(
        Guid id,
        DecideEgressApprovalRequest body,
        [NotBody] Person caller,
        [NotBody] Scene scene,
        IDocumentSession session,
        TimeProvider clock,
        EngagementSettings engagement,
        CancellationToken ct)
    {
        var req = scene.Request;
        var now = clock.GetUtcNow();
        var decision = body.Decision!.Trim().ToLowerInvariant();

        req.Status = decision switch
        {
            "once" => EgressApprovalStatus.ApprovedOnce,
            "workspace" => EgressApprovalStatus.ApprovedWorkspace,
            _ => EgressApprovalStatus.Denied,
        };
        req.DecidedAt = now;
        req.DecidedBy = caller.Id;
        session.Store(req);

        var outgoing = new OutgoingMessages();

        if (decision is "once" or "workspace")
        {
            var scope = decision == "once" ? WorkspaceEgressGrantScope.Temporary : WorkspaceEgressGrantScope.Workspace;
            DateTimeOffset? expiresAt = decision == "once" ? now.Add(EgressApprovalRules.OnceDuration) : null;
            foreach (var host in req.Hosts)
            {
                session.Insert(new WorkspaceEgressGrant
                {
                    Id = Guid.NewGuid(),
                    OrgId = req.OrgId,
                    WorkspaceKey = req.WorkspaceKey,
                    HostPattern = host,
                    Scope = scope,
                    GrantedBy = caller.Id,
                    GrantedAt = now,
                    ExpiresAt = expiresAt,
                    ThreadId = req.ThreadId,
                });
            }
            session.Insert(OrgAudit.Of(req.OrgId, OrgAuditKind.WorkspaceEgressGranted, caller.Id, now));

            var mention = !string.IsNullOrWhiteSpace(req.Agent) && scene.Room.Agents.Contains(req.Agent)
                ? $"@{req.Agent} "
                : "";
            var scopeText = decision == "once" ? "for 15 minutes" : "for this workspace";
            var confirmationText = $"{mention}Allowed outbound access to {string.Join(", ", req.Hosts)} {scopeText}.";
            var (_, postCascade, _) = await ThreadPosting.PostAsync(
                session,
                scene.Room,
                req.ThreadId,
                caller,
                confirmationText,
                clock,
                engagement,
                ct);
            outgoing.AddRange(postCascade);
        }

        outgoing.Add(new EgressApprovalRequestUpdated(req.Id, req.ThreadId));
        return (EgressApprovalRequestView.Of(req, canDecide: true), outgoing);
    }
}
