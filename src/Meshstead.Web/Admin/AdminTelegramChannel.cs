using Marten;
using Meshstead.Channels;
using Meshstead.Channels.Telegram;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.Web.Channels;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// Admin status of the org's Telegram bot channel. Uses operating fields only (no user content or secrets).
/// </summary>
public sealed record TelegramAdminView(
    bool Enabled,
    bool TokenSet,
    string? TokenLast4,
    string? BotHandle,
    bool Running,
    int LinkedCount);

public static class AdminTelegramChannelEndpoint
{
    public static async Task<(ChannelConfig? Config, int LinkedCount)> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var configTask = batch.Load<ChannelConfig>(ChannelIds.ConfigId(caller.OrgId, TelegramChannel.Id));
        var countTask = batch.Query<ChannelAccount>()
            .Count(a => a.OrgId == caller.OrgId && a.ChannelId == TelegramChannel.Id);
        await batch.Execute(ct);
        return (await configTask, (int)await countTask);
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/channels/telegram")]
    public static TelegramAdminView Get(
        [NotBody] ChannelConfig? config,
        [NotBody] int linkedCount,
        TelegramPollingSignal signal) => config is null
        ? new TelegramAdminView(false, false, null, null, false, linkedCount)
        : new TelegramAdminView(
            config.Enabled,
            !string.IsNullOrEmpty(config.ProtectedSecret),
            config.SecretLast4,
            config.BotHandle,
            config.Enabled && signal.IsRunning,
            linkedCount);
}
