using Marten;
using Meshstead.Channels;
using Meshstead.Channels.Slack;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Meshstead.Web.Channels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public static class PutSlackChannelEndpoint
{
    public static Task<ChannelConfig?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<ChannelConfig>(ChannelIds.ConfigId(caller.OrgId, SlackChannel.Id), ct);

    public static Task<(ProblemDetails, SlackBotInfo?)> ValidateAsync(
        PutSlackChannel cmd,
        [NotBody] ChannelConfig? existing,
        [NotBody] Person caller,
        IQuerySession session,
        ISlackApi api,
        ISecretProtector protector,
        CancellationToken ct) =>
        SlackBotConfigHelper.ValidateAsync(
            cmd,
            ChannelIds.ConfigId(caller.OrgId, SlackChannel.Id),
            caller.OrgId,
            existing,
            session,
            api,
            protector,
            ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/channels/slack"), EmptyResponse]
    public static IStorageAction<ChannelConfig> Put(
        PutSlackChannel cmd,
        [NotBody] ChannelConfig? existing,
        [NotBody] SlackBotInfo? bot,
        [NotBody] Person caller,
        ISecretProtector protector,
        SlackSocketSignal signal,
        TimeProvider clock) =>
        SlackBotConfigHelper.BuildStoreAction(
            cmd,
            ChannelIds.ConfigId(caller.OrgId, SlackChannel.Id),
            agentId: null,
            existing,
            bot,
            caller,
            protector,
            signal,
            clock);
}
