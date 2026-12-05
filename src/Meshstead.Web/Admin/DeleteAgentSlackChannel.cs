using Marten;
using Meshstead.Agents;
using Meshstead.Channels;
using Meshstead.Channels.Slack;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.Web.Channels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public static class DeleteAgentSlackChannelEndpoint
{
    public static async Task<(ProblemDetails, ChannelConfig?)> LoadAsync(
        string agentId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        if (!AgentId.TryParse(agentId, out var parsed))
            return (Refusals.NotFound(), null);

        var existing = await session.LoadAsync<ChannelConfig>(
            ChannelIds.AgentConfigId(caller.OrgId, SlackChannel.Id, parsed.Value), ct);
        return (WolverineContinue.NoProblems, existing);
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/channels/slack/agents/{agentId}"), EmptyResponse]
    public static IStorageAction<ChannelConfig> Delete(
        string agentId,
        [NotBody] ChannelConfig? existing,
        SlackSocketSignal signal)
    {
        if (existing is null)
            return Storage.Nothing<ChannelConfig>();

        signal.NotifyChanged();
        return Storage.Delete(existing);
    }
}
