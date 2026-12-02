using Marten;
using Meshstead.Agents;
using Meshstead.Channels;
using Meshstead.Channels.Telegram;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.Web.Channels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class DeleteAgentTelegramChannelEndpoint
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
            ChannelIds.AgentConfigId(caller.OrgId, TelegramChannel.Id, parsed.Value), ct);
        return (WolverineContinue.NoProblems, existing);
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/channels/telegram/agents/{agentId}"), EmptyResponse]
    public static async Task Delete(
        string agentId,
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
