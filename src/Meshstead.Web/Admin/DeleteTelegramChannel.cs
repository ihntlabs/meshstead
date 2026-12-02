using Marten;
using Meshstead.Channels;
using Meshstead.Channels.Telegram;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.Web.Channels;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class DeleteTelegramChannelEndpoint
{
    public static Task<ChannelConfig?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<ChannelConfig>(ChannelIds.ConfigId(caller.OrgId, TelegramChannel.Id), ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/channels/telegram"), EmptyResponse]
    public static async Task Delete(
        [NotBody] ChannelConfig? existing,
        IDocumentSession session,
        TelegramPollingSignal signal,
        CancellationToken ct)
    {
        if (existing is null)
            return;

        session.Delete(existing);
        await session.SaveChangesAsync(ct);
        signal.NotifyChanged();
    }
}
