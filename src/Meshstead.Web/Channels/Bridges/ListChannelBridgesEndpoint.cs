using Marten;
using Meshstead.Channels;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Channels.Bridges;

public static class ListChannelBridgesEndpoint
{
    public static async Task<(IReadOnlyList<ChannelBridgeConfig> Bridges, IReadOnlyDictionary<string, int> LinkedCounts)> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var bridgesTask = batch.Query<ChannelBridgeConfig>()
            .Where(b => b.OrgId == caller.OrgId)
            .OrderBy(b => b.Slug)
            .ToList();
        var accountsTask = batch.Query<ChannelAccount>()
            .Where(a => a.OrgId == caller.OrgId)
            .ToList();
        await batch.Execute(ct);

        var bridges = await bridgesTask;
        var counts = (await accountsTask)
            .GroupBy(a => a.ChannelId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        return (bridges, counts);
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/channels/bridges")]
    public static IReadOnlyList<ChannelBridgeView> Get(
        [NotBody] IReadOnlyList<ChannelBridgeConfig> bridges,
        [NotBody] IReadOnlyDictionary<string, int> linkedCounts,
        PublicUrl publicUrl) =>
        [.. bridges.Select(b => ChannelBridgeView.Of(b, publicUrl, linkedCounts.GetValueOrDefault(b.ChannelId)))];
}
