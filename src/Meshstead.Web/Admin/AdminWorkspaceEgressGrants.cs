using Marten;
using Meshstead.Egress;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record WorkspaceEgressGrantView(
    Guid Id,
    string WorkspaceKey,
    string HostPattern,
    string Scope,
    string GrantedByName,
    DateTimeOffset GrantedAt,
    DateTimeOffset? ExpiresAt);

public static class ListWorkspaceEgressGrantsEndpoint
{
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/workspace-network/grants")]
    public static async Task<IReadOnlyList<WorkspaceEgressGrantView>> Get(
        [NotBody] Person caller,
        IQuerySession session,
        WorkspaceEgressGrantStore store,
        TimeProvider clock,
        CancellationToken ct)
    {
        var orgId = new OrgId(caller.OrgId);
        var grants = await store.ListActiveForOrgAsync(session, orgId, clock.GetUtcNow(), ct);
        if (grants.Count == 0) return [];

        var actorIds = grants.Select(g => g.GrantedBy).Distinct().ToList();
        var actors = (await session.LoadManyAsync<Person>(ct, actorIds))
            .Where(p => p.OrgId == caller.OrgId)
            .ToDictionary(p => p.Id, p => p.DisplayName);
        var list = new List<WorkspaceEgressGrantView>(grants.Count);
        foreach (var g in grants)
        {
            var actorName = actors.TryGetValue(g.GrantedBy, out var displayName)
                ? displayName
                : "Someone";
            list.Add(new WorkspaceEgressGrantView(
                g.Id,
                g.WorkspaceKey,
                g.HostPattern,
                g.Scope == WorkspaceEgressGrantScope.Temporary ? "temporary" : "workspace",
                actorName,
                g.GrantedAt,
                g.ExpiresAt));
        }
        return list;
    }
}

public static class RevokeWorkspaceEgressGrantEndpoint
{
    public static async Task<(ProblemDetails, WorkspaceEgressGrant?)> LoadAsync(
        Guid grantId,
        [NotBody] Person caller,
        IQuerySession session,
        WorkspaceEgressGrantStore store,
        CancellationToken ct)
    {
        var grant = await store.FindByIdAsync(session, grantId, ct);
        if (grant is null || grant.OrgId != caller.OrgId)
            return (Refusals.NotFound(), null);
        return (WolverineContinue.NoProblems, grant);
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/workspace-network/grants/{grantId}"), EmptyResponse]
    public static (IStorageAction<WorkspaceEgressGrant>, IStorageAction<OrgAudit>, OutgoingMessages) Delete(
        [NotBody] WorkspaceEgressGrant grant,
        [NotBody] Person caller,
        TimeProvider clock) =>
        (
            Storage.Delete(grant),
            Storage.Insert(OrgAudit.Of(caller.OrgId, OrgAuditKind.WorkspaceEgressGrantRevoked, caller.Id, clock.GetUtcNow())),
            [new WorkspaceNetworkTurnedOff(caller.OrgId)]
        );
}
