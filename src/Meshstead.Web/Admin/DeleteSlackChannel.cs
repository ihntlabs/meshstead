using Marten;
using Meshstead.Channels;
using Meshstead.Channels.Slack;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.Web.Channels;
using Microsoft.AspNetCore.Authorization;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public static class DeleteSlackChannelEndpoint
{
    public static Task<ChannelConfig?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<ChannelConfig>(ChannelIds.ConfigId(caller.OrgId, SlackChannel.Id), ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/channels/slack"), EmptyResponse]
    public static (IStorageAction<ChannelConfig>, OutgoingMessages) Delete([NotBody] ChannelConfig? existing) =>
        existing is null
            ? (Storage.Nothing<ChannelConfig>(), [])
            : (Storage.Delete(existing), [new SlackSocketConfigChanged()]);
}
