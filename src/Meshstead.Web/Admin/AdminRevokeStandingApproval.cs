using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class AdminRevokeStandingApprovalEndpoint
{
    /// <summary>
    /// An admin takes back anyone's standing rule in the circle (Jeff, 2026-11-11: revoking only reduces authority), named by
    /// the handle the admin list shows (<see cref="StandingApprovalRule.Handle"/>); a rule's id names nothing here. No route
    /// lets an admin make, change or bring back someone's rule. When the rule was someone else's, its owner is told
    /// (<see cref="StandingApprovalTakenBackNotice"/>, after the commit). 204, or 404 for no active rule with that handle.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/standing-approvals/{handle}")]
    public static async Task<(IResult, OutgoingMessages)> Delete(Guid handle, ClaimsPrincipal user, IDocumentSession session, TimeProvider clock,
        CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var named = await session.Query<StandingApprovalRule>()
            .Where(r => r.Handle == handle && r.CircleId == caller.CircleId)
            .Select(r => r.Id)
            .ToListAsync(ct);
        if (named.Count != 1) return (Results.NotFound(), []);
        // Looked up again on the rule's stream, version checked: a handle made stale by a revoke and re-grant in between
        // names nothing.
        var revoked = await StandingApprovalRevocation.RevokeAsync(session, named[0], caller.CircleId, caller.Id, r => r.Handle == handle,
            clock.GetUtcNow(), ct);
        if (revoked is null) return (Results.NotFound(), []);
        return (Results.NoContent(), revoked.Owner == caller.Id ? [] : [new StandingApprovalTakenBackNotice(revoked.Owner, revoked.Id)]);
    }
}
