using Marten;
using Meshstead.Channels;
using Meshstead.Orgs;
using Wolverine.Http;

namespace Meshstead.Web.Channels;

public sealed record MyChannelView(
    string ChannelId,
    string DisplayName,
    bool Configured,
    string? BotHandle,
    bool Linked,
    bool DeliveryEnabled,
    string? ExternalDisplay,
    DateTimeOffset? LinkedAt,
    DateTimeOffset? LastDeliveredAt,
    string? ActiveAgentId);

public static class ListMyChannelsEndpoint
{
    [WolverineGet("/api/me/channels")]
    public static async Task<IReadOnlyList<MyChannelView>> Get(
        [NotBody] Person caller,
        IQuerySession session,
        ChannelDirectory channels,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var configsTask = batch.Query<ChannelConfig>()
            .Where(c => c.OrgId == caller.OrgId && c.Enabled)
            .ToList();
        var accountsTask = batch.Query<ChannelAccount>()
            .Where(a => a.OrgId == caller.OrgId && a.PersonId == caller.Id)
            .ToList();
        await batch.Execute(ct);

        var configs = (await configsTask).ToDictionary(c => c.ChannelId, StringComparer.Ordinal);
        var accounts = (await accountsTask).ToDictionary(a => a.ChannelId, StringComparer.Ordinal);

        return channels.All.Select(ch =>
        {
            configs.TryGetValue(ch.ChannelId, out var cfg);
            accounts.TryGetValue(ch.ChannelId, out var acct);
            var configured = cfg is not null && !string.IsNullOrEmpty(cfg.ProtectedSecret);
            return new MyChannelView(
                ch.ChannelId,
                ch.DisplayName,
                configured,
                cfg?.BotHandle,
                acct is not null,
                acct?.DeliveryEnabled ?? false,
                acct?.ExternalDisplay,
                acct?.LinkedAt,
                acct?.LastDeliveredAt,
                acct?.ActiveAgentId);
        }).ToList();
    }
}
