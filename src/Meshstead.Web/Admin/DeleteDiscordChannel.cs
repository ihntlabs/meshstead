using Marten;
using Meshstead.Channels;
using Meshstead.Channels.Discord;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.Web.Channels;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class DeleteDiscordChannelEndpoint
{
    public static Task<ChannelConfig?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<ChannelConfig>(ChannelIds.ConfigId(caller.OrgId, DiscordChannel.Id), ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/channels/discord"), EmptyResponse]
    public static async Task Delete(
        [NotBody] ChannelConfig? existing,
        IDocumentSession session,
        DiscordGatewaySignal signal,
        CancellationToken ct)
    {
        if (existing is null)
            return;

        session.Delete(existing);
        await session.SaveChangesAsync(ct);
        signal.NotifyChanged();
    }
}
