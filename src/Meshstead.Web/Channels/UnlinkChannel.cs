using Marten;
using Meshstead.Channels;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Channels;

public static class UnlinkChannelEndpoint
{
    public static async Task<ProblemDetails> LoadAsync(
        string channelId,
        [NotBody] Person caller,
        IQuerySession session,
        ChannelDirectory channels,
        CancellationToken ct)
    {
        if (channels.Has(channelId))
            return WolverineContinue.NoProblems;

        if (ChannelBridgeRules.TryParseChannelId(channelId, out var slug))
        {
            var exists = await session.Query<ChannelBridgeConfig>()
                .AnyAsync(b => b.OrgId == caller.OrgId && b.Slug == slug, ct);
            if (exists)
                return WolverineContinue.NoProblems;

            var hasAccount = await session.Query<ChannelAccount>()
                .AnyAsync(a => a.OrgId == caller.OrgId && a.PersonId == caller.Id && a.ChannelId == channelId, ct);
            if (hasAccount)
                return WolverineContinue.NoProblems;

            var hasCode = await session.Query<ChannelLinkCode>()
                .AnyAsync(c => c.OrgId == caller.OrgId && c.PersonId == caller.Id && c.ChannelId == channelId && c.UsedAt == null, ct);
            if (hasCode)
                return WolverineContinue.NoProblems;
        }

        return Refusals.NotFound();
    }

    [WolverineDelete("/api/me/channels/{channelId}"), EmptyResponse]
    public static async Task Delete(
        string channelId,
        [NotBody] Person caller,
        IDocumentSession session,
        CancellationToken ct)
    {
        var accounts = await session.Query<ChannelAccount>()
            .Where(a => a.OrgId == caller.OrgId && a.PersonId == caller.Id && a.ChannelId == channelId)
            .ToListAsync(ct);
        foreach (var account in accounts)
            session.Delete(account);

        var codes = await session.Query<ChannelLinkCode>()
            .Where(c => c.OrgId == caller.OrgId && c.PersonId == caller.Id && c.ChannelId == channelId && c.UsedAt == null)
            .ToListAsync(ct);
        foreach (var code in codes)
            session.Delete(code);
    }
}
