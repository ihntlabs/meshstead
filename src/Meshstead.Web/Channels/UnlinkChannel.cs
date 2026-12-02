using Marten;
using Meshstead.Channels;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Channels;

public static class UnlinkChannelEndpoint
{
    public static ProblemDetails LoadAsync(string channelId, ChannelDirectory channels) =>
        channels.Has(channelId) ? WolverineContinue.NoProblems : Refusals.NotFound();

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
