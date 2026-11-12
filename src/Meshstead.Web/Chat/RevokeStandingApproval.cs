using System.Security.Claims;
using Marten;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class RevokeStandingApprovalEndpoint
{
    /// <summary>
    /// Takes back one of the caller's own standing rules: the next matching call asks again; a card already waiting is
    /// untouched. 204, or 404 for a rule that is not the caller's, is already taken back, or does not exist (not told apart).
    /// </summary>
    [WolverineDelete("/api/me/standing-approvals/{ruleId}")]
    public static async Task<IResult> Delete(Guid ruleId, ClaimsPrincipal user, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var revoked = await StandingApprovalRevocation.RevokeAsync(session, ruleId, caller.CircleId, caller.Id,
            rule => rule.Owner == caller.Id, clock.GetUtcNow(), ct);
        return revoked is null ? Results.NotFound() : Results.NoContent();
    }
}

/// <summary>Taking back a standing rule, from either route. Revoking only ever reduces what runs without asking.</summary>
internal static class StandingApprovalRevocation
{
    /// <summary>
    /// Appends <see cref="StandingApprovalRevoked"/> to rule <paramref name="ruleId"/> when it is active, in
    /// <paramref name="circleId"/>, and <paramref name="may"/> says so; returns the rule as it was, or null when nothing was
    /// done. The rule's stream is written with its version checked: a revoke that races another write of the same rule
    /// is a 409, never a lost write.
    /// </summary>
    public static async Task<StandingApprovalRule?> RevokeAsync(IDocumentSession session, Guid ruleId, Guid circleId, Guid by,
        Func<StandingApprovalRule, bool> may, DateTimeOffset now, CancellationToken ct)
    {
        var stream = await session.Events.FetchForWriting<StandingApprovalRule>(ruleId, ct);
        if (stream.Aggregate is not { Active: true } rule || rule.CircleId != circleId || !may(rule)) return null;
        stream.AppendOne(new StandingApprovalRevoked(ruleId, by, now));
        return rule;
    }
}
