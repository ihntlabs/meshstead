using Marten;
using Meshstead.Agents;
using Meshstead.Channels;
using Meshstead.Channels.Telegram;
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

public static class PutAgentTelegramChannelEndpoint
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
        var configTask = batch.Load<ChannelConfig>(ChannelIds.AgentConfigId(caller.OrgId, TelegramChannel.Id, parsedAgent.Value));
        await batch.Execute(ct);

        var agent = await agentTask;
        if (agent is null || agent.OrgId != caller.OrgId)
            return (Refusals.NotFound(), null, null);
        if (agent.OwnerPersonId is { } owner && owner != caller.Id)
            return (Refusals.NotFound(), null, null);
        if (agent.IsPersonalExternal)
            return (Refusals.BadRequest(RoomRules.PersonalExternalSharedRoomRefusal), null, null);
        if (agent.Runtime == AgentRuntimeKind.ExternalAcp && agent.OwnerPersonId is null)
            return (Refusals.BadRequest(Meshstead.Devices.WorkspaceHostAccess.PrivateRoomRefusal), null, null);

        return (WolverineContinue.NoProblems, agent, await configTask);
    }

    public static Task<(ProblemDetails, TelegramBotInfo?)> ValidateAsync(
        PutTelegramChannel cmd,
        [NotBody] AgentDefinition agent,
        [NotBody] ChannelConfig? existing,
        [NotBody] Person caller,
        IQuerySession session,
        ITelegramBotApi api,
        ISecretProtector protector,
        CancellationToken ct) =>
        TelegramBotConfigHelper.ValidateAsync(
            cmd,
            ChannelIds.AgentConfigId(caller.OrgId, TelegramChannel.Id, agent.Id),
            caller.OrgId,
            existing,
            session,
            api,
            protector,
            ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/channels/telegram/agents/{agentId}"), EmptyResponse]
    public static (IStorageAction<ChannelConfig>, OutgoingMessages) Put(
        string agentId,
        PutTelegramChannel cmd,
        [NotBody] AgentDefinition agent,
        [NotBody] ChannelConfig? existing,
        [NotBody] TelegramBotInfo? bot,
        [NotBody] Person caller,
        ISecretProtector protector,
        TimeProvider clock) =>
        TelegramBotConfigHelper.BuildStoreAction(
            cmd,
            ChannelIds.AgentConfigId(caller.OrgId, TelegramChannel.Id, agent.Id),
            agent.Id,
            existing,
            bot,
            caller,
            protector,
            clock);
}
