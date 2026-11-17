using JasperFx.Events;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class AdminRevokeStandingApprovalEndpoint
{
    /// <summary>
    /// The rule the handle names in the caller's org, fetched for writing (its stream's version is checked at the commit). A handle
    /// that names no rule in the org, or more than one, is a 404 problem with the fixed RFC body (<see cref="Refusals.NotFound"/>),
    /// and nothing is fetched. The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    // Idiom deviation: the rule's stream is fetched by hand rather than by [WriteAggregate] (skill marten-aggregate-handler-workflow,
    // "Manually calling FetchForWriting when Wolverine does it for you"): the route carries the rule's handle, never its id, and the
    // id is found by a query in the caller's org. [WriteAggregate] takes its identity from a route, query, header, claim or body
    // value, or from a static method (FromMethod) that must return the id synchronously; Wolverine 6.64.0 refuses an async one at
    // startup ("Could not find a public static method ... returning System.Guid"). Nor can a synchronous FromMethod read a value this
    // LoadAsync found: the chain applies its parameter attributes, the [WriteAggregate] load among them, before it weaves the class's
    // before-methods, so the aggregate would be fetched ahead of any loader (WolverineFx.Http 6.64.0, HttpChain's constructor:
    // applyAttributesAndConfigureMethods, then ApplyImpliedMiddlewareFromHandlers; seen by review 1). The stream is then used as the
    // same skill's "Using IEventStream<T> directly" shows, in the chain's one session, its version checked at the one commit.
    public static async Task<(ProblemDetails, IEventStream<StandingApprovalRule>?)> LoadAsync(Guid handle, [NotBody] Person caller,
        IDocumentSession session, CancellationToken ct)
    {
        var named = await session.Query<StandingApprovalRule>()
            .Where(r => r.Handle == handle && r.OrgId == caller.OrgId)
            .Select(r => r.Id)
            .ToListAsync(ct);
        if (named.Count != 1) return (Refusals.NotFound(), null);
        return (WolverineContinue.NoProblems, await session.Events.FetchForWriting<StandingApprovalRule>(named[0], ct));
    }

    /// <summary>
    /// The rule as fetched must still be one an admin may take back by this handle (<see cref="StandingApprovalRevocation.Revocable"/>:
    /// active, in the caller's org, and still named by the handle, so a handle made stale by a revoke and a re-grant in between names
    /// nothing); otherwise the same 404 problem.
    /// </summary>
    public static ProblemDetails Validate(Guid handle, [NotBody] IEventStream<StandingApprovalRule> rule, [NotBody] Person caller) =>
        StandingApprovalRevocation.Revocable(rule.Aggregate, caller.OrgId, r => r.Handle == handle) ? WolverineContinue.NoProblems : Refusals.NotFound();

    /// <summary>
    /// An admin takes back anyone's standing rule in the org (allowed because revoking only reduces authority), named by
    /// the handle the admin list shows (<see cref="StandingApprovalRule.Handle"/>); a rule's id names nothing here. No route
    /// lets an admin make, change or bring back someone's rule. When the rule was someone else's, its owner is told
    /// (<see cref="StandingApprovalTakenBackNotice"/>, after the commit). 204, or a 404 problem (<see cref="LoadAsync"/>,
    /// <see cref="Validate"/>) for no active rule with that handle. The revocation is appended to the stream fetched for writing, in
    /// the endpoint's one commit: a revoke that races another write of the same rule is a 409, never a lost write.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/standing-approvals/{handle}"), EmptyResponse]
    public static OutgoingMessages Delete([NotBody] IEventStream<StandingApprovalRule> rule, [NotBody] Person caller, TimeProvider clock)
    {
        var owner = rule.Aggregate!.Owner;
        rule.AppendOne(new StandingApprovalRevoked(rule.Id, caller.Id, clock.GetUtcNow()));
        return owner == caller.Id ? [] : [new StandingApprovalTakenBackNotice(owner, rule.Id)];
    }
}
