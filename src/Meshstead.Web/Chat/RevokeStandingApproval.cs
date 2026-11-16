using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Chat;

public static class RevokeStandingApprovalEndpoint
{
    /// <summary>
    /// The rule must be one the caller may take back (<see cref="StandingApprovalRevocation.Revocable"/>: active, in the caller's org,
    /// and their own); anything else, a rule that does not exist included, is the same 404 problem with the fixed RFC body (not told
    /// apart). The rule is the one <see cref="Delete"/>'s <c>[WriteAggregate]</c> fetched for writing.
    /// </summary>
    public static ProblemDetails Validate([NotBody] StandingApprovalRule? rule, [NotBody] Person caller) =>
        StandingApprovalRevocation.Revocable(rule, caller.OrgId, r => r.Owner == caller.Id) ? WolverineContinue.NoProblems : Refusals.NotFound();

    /// <summary>
    /// Takes back one of the caller's own standing rules: the next matching call asks again; a card already waiting is
    /// untouched. 204, or a 404 problem (<see cref="Validate"/>) for a rule that is not the caller's, is already taken back, or does not
    /// exist (not told apart). The rule's stream is written with its version checked (the aggregate handler workflow's
    /// <c>FetchForWriting</c>): a revoke that races another write of the same rule is a 409, never a lost write.
    /// </summary>
    [WolverineDelete("/api/me/standing-approvals/{ruleId}"), EmptyResponse]
    public static StandingApprovalRevoked Delete(Guid ruleId, [WriteAggregate("ruleId", Required = false)] StandingApprovalRule? rule, [NotBody] Person caller,
        TimeProvider clock) =>
        new(ruleId, caller.Id, clock.GetUtcNow());
}

/// <summary>Taking back a standing rule, from either route. Revoking only ever reduces what runs without asking.</summary>
internal static class StandingApprovalRevocation
{
    /// <summary>Whether <paramref name="rule"/> may be taken back: it is there, active, in <paramref name="orgId"/>, and <paramref name="may"/> says so.</summary>
    public static bool Revocable(StandingApprovalRule? rule, Guid orgId, Func<StandingApprovalRule, bool> may) =>
        rule is { Active: true } && rule.OrgId == orgId && may(rule);

    /// <summary>
    /// Appends <see cref="StandingApprovalRevoked"/> to rule <paramref name="ruleId"/> when it is <see cref="Revocable"/>; returns the
    /// rule as it was, or null when nothing was done. The rule's stream is written with its version checked: a revoke that races
    /// another write of the same rule is a 409, never a lost write.
    /// </summary>
    public static async Task<StandingApprovalRule?> RevokeAsync(IDocumentSession session, Guid ruleId, Guid orgId, Guid by,
        Func<StandingApprovalRule, bool> may, DateTimeOffset now, CancellationToken ct)
    {
        var stream = await session.Events.FetchForWriting<StandingApprovalRule>(ruleId, ct);
        if (!Revocable(stream.Aggregate, orgId, may)) return null;
        stream.AppendOne(new StandingApprovalRevoked(ruleId, by, now));
        return stream.Aggregate;
    }
}
