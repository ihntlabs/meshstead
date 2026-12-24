using Marten;
using Meshstead.Channels;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Channels.Bridges;

public sealed record DeleteChannelBridgePlan(
    ChannelBridgeConfig Bridge,
    IReadOnlyList<ChannelAccount> Accounts,
    IReadOnlyList<ChannelLinkCode> LinkCodes);

public static class DeleteChannelBridgeEndpoint
{
    public static async Task<(ProblemDetails, DeleteChannelBridgePlan?)> LoadAsync(
        string slug,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var normalized = ChannelBridgeRules.NormalizeSlug(slug);
        if (!ChannelBridgeRules.IsValidSlug(normalized))
            return (Refusals.NotFound(), null);

        var existing = await session.Query<ChannelBridgeConfig>()
            .FirstOrDefaultAsync(b => b.OrgId == caller.OrgId && b.Slug == normalized, ct);
        if (existing is null)
            return (Refusals.NotFound(), null);

        var accounts = await session.Query<ChannelAccount>()
            .Where(a => a.OrgId == caller.OrgId && a.ChannelId == existing.ChannelId)
            .ToListAsync(ct);
        var linkCodes = await session.Query<ChannelLinkCode>()
            .Where(c => c.OrgId == caller.OrgId && c.ChannelId == existing.ChannelId)
            .ToListAsync(ct);

        return (WolverineContinue.NoProblems, new DeleteChannelBridgePlan(existing, accounts, linkCodes));
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/channels/bridges/{slug}"), EmptyResponse]
    public static IEnumerable<IMartenOp> Delete(
        string slug,
        [NotBody] DeleteChannelBridgePlan plan,
        ChannelDirectory channels)
    {
        channels.RemoveBridge(plan.Bridge.OrgId, plan.Bridge.Slug);
        yield return MartenOps.Delete(plan.Bridge);
        foreach (var account in plan.Accounts)
            yield return MartenOps.Delete(account);
        foreach (var code in plan.LinkCodes)
            yield return MartenOps.Delete(code);
    }
}
