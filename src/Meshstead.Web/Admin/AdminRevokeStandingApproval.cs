using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class AdminRevokeStandingApprovalEndpoint
{
    /// <summary>
    /// An admin takes back anyone's standing rule in the circle (Jeff, 2026-11-11: revoking only reduces authority). No route
    /// lets an admin make, change or bring back someone's rule. When the rule was someone else's, its owner is told
    /// (<see cref="StandingApprovalTakenBackNotice"/>, after the commit). 204, or 404 for no such active rule.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/standing-approvals/{ruleId}")]
    public static async Task<(IResult, OutgoingMessages)> Delete(Guid ruleId, ClaimsPrincipal user, IDocumentSession session, TimeProvider clock,
        CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var revoked = await StandingApprovalRevocation.RevokeAsync(session, ruleId, caller.CircleId, caller.Id, _ => true, clock.GetUtcNow(), ct);
        if (revoked is null) return (Results.NotFound(), []);
        return (Results.NoContent(), revoked.Owner == caller.Id ? [] : [new StandingApprovalTakenBackNotice(revoked.Owner, ruleId)]);
    }
}
