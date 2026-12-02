using Marten;
using Meshstead.Channels;
using Meshstead.Channels.Telegram;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Meshstead.Web.Channels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class PutTelegramChannelEndpoint
{
    public static Task<ChannelConfig?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<ChannelConfig>(ChannelIds.ConfigId(caller.OrgId, TelegramChannel.Id), ct);

    public static Task<(ProblemDetails, TelegramBotInfo?)> ValidateAsync(
        PutTelegramChannel cmd,
        [NotBody] ChannelConfig? existing,
        [NotBody] Person caller,
        IQuerySession session,
        ITelegramBotApi api,
        ISecretProtector protector,
        CancellationToken ct) =>
        TelegramBotConfigHelper.ValidateAsync(
            cmd,
            ChannelIds.ConfigId(caller.OrgId, TelegramChannel.Id),
            caller.OrgId,
            existing,
            session,
            api,
            protector,
            ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/channels/telegram"), EmptyResponse]
    public static Task Put(
        PutTelegramChannel cmd,
        [NotBody] ChannelConfig? existing,
        [NotBody] TelegramBotInfo? bot,
        [NotBody] Person caller,
        IDocumentSession session,
        ISecretProtector protector,
        TelegramPollingSignal signal,
        TimeProvider clock,
        CancellationToken ct) =>
        TelegramBotConfigHelper.SaveAsync(
            cmd,
            ChannelIds.ConfigId(caller.OrgId, TelegramChannel.Id),
            agentId: null,
            existing,
            bot,
            caller,
            session,
            protector,
            signal,
            clock,
            ct);
}
