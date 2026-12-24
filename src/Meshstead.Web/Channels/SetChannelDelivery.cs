using Marten;
using Meshstead.Channels;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Channels;

public sealed record SetChannelDeliveryRequest(bool Enabled);

public static class SetChannelDeliveryEndpoint
{
    public static async Task<(ProblemDetails, ChannelAccount?)> LoadAsync(
        string channelId,
        [NotBody] Person caller,
        IQuerySession session,
        ChannelDirectory channels,
        CancellationToken ct)
    {
        if (!channels.Has(channelId) && !ChannelBridgeRules.IsBridgeChannelId(channelId))
            return (Refusals.NotFound(), null);

        var account = await session.Query<ChannelAccount>()
            .Where(a => a.OrgId == caller.OrgId && a.PersonId == caller.Id && a.ChannelId == channelId)
            .FirstOrDefaultAsync(ct);
        if (account is null)
            return (Refusals.NotFound(), null);

        return (WolverineContinue.NoProblems, account);
    }

    [WolverinePut("/api/me/channels/{channelId}/delivery"), EmptyResponse]
    public static Update<ChannelAccount> Put(
        string channelId,
        SetChannelDeliveryRequest req,
        [NotBody] ChannelAccount account)
    {
        account.DeliveryEnabled = req.Enabled;
        return Storage.Update(account);
    }
}
