using Marten;
using Meshstead.Agents;
using Meshstead.Channels;
using Meshstead.Channels.Discord;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Meshstead.Web.Channels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class PutAgentDiscordChannelEndpoint
{
    public static async Task<(ProblemDetails, AgentDefinition?, ChannelConfig?)> LoadAsync(
        string agentId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        if (!AgentId.TryParse(agentId, out var parsedAgent))
            return (Refusals.NotFound(), null, null);

        var batch = session.CreateBatchQuery();
        var agentTask = batch.Load<AgentDefinition>(parsedAgent.Value);
        var configTask = batch.Load<ChannelConfig>(ChannelIds.AgentConfigId(caller.OrgId, DiscordChannel.Id, parsedAgent.Value));
        await batch.Execute(ct);

        var agent = await agentTask;
        if (agent is null || agent.OrgId != caller.OrgId)
            return (Refusals.NotFound(), null, null);

        return (WolverineContinue.NoProblems, agent, await configTask);
    }

    public static Task<(ProblemDetails, DiscordBotInfo?)> ValidateAsync(
        PutDiscordChannel cmd,
        [NotBody] AgentDefinition agent,
        [NotBody] ChannelConfig? existing,
        [NotBody] Person caller,
        IQuerySession session,
        IDiscordBotApi api,
        ISecretProtector protector,
        CancellationToken ct) =>
        DiscordBotConfigHelper.ValidateAsync(
            cmd,
            ChannelIds.AgentConfigId(caller.OrgId, DiscordChannel.Id, agent.Id),
            caller.OrgId,
            existing,
            session,
            api,
            protector,
            ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/channels/discord/agents/{agentId}"), EmptyResponse]
    public static Task Put(
        string agentId,
        PutDiscordChannel cmd,
        [NotBody] AgentDefinition agent,
        [NotBody] ChannelConfig? existing,
        [NotBody] DiscordBotInfo? bot,
        [NotBody] Person caller,
        IDocumentSession session,
        ISecretProtector protector,
        DiscordGatewaySignal signal,
        TimeProvider clock,
        CancellationToken ct) =>
        DiscordBotConfigHelper.SaveAsync(
            cmd,
            ChannelIds.AgentConfigId(caller.OrgId, DiscordChannel.Id, agent.Id),
            agent.Id,
            existing,
            bot,
            caller,
            session,
            protector,
            signal,
            clock,
            ct);
}
