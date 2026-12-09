using Marten;
using Meshstead.Channels;
using Meshstead.Channels.Discord;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Meshstead.Web.Channels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public static class PutDiscordChannelEndpoint
{
    public static Task<ChannelConfig?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<ChannelConfig>(ChannelIds.ConfigId(caller.OrgId, DiscordChannel.Id), ct);

    public static Task<(ProblemDetails, DiscordBotInfo?)> ValidateAsync(
        PutDiscordChannel cmd,
        [NotBody] ChannelConfig? existing,
        [NotBody] Person caller,
        IQuerySession session,
        IDiscordBotApi api,
        ISecretProtector protector,
        CancellationToken ct) =>
        DiscordBotConfigHelper.ValidateAsync(
            cmd,
            ChannelIds.ConfigId(caller.OrgId, DiscordChannel.Id),
            caller.OrgId,
            existing,
            session,
            api,
            protector,
            ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/channels/discord"), EmptyResponse]
    public static (IStorageAction<ChannelConfig>, OutgoingMessages) Put(
        PutDiscordChannel cmd,
        [NotBody] ChannelConfig? existing,
        [NotBody] DiscordBotInfo? bot,
        [NotBody] Person caller,
        ISecretProtector protector,
        TimeProvider clock) =>
        DiscordBotConfigHelper.BuildStoreAction(
            cmd,
            ChannelIds.ConfigId(caller.OrgId, DiscordChannel.Id),
            agentId: null,
            existing,
            bot,
            caller,
            protector,
            clock);
}
