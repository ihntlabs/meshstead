using Marten;
using Meshstead.Agents;
using Meshstead.Channels;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Admin;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Channels;

public sealed record SetChannelDefaultAgentRequest(string AgentId);

public static class SetChannelDefaultAgentEndpoint
{
    public static async Task<(ProblemDetails, ChannelAccount?)> LoadAsync(
        string channelId,
        [NotBody] Person caller,
        IQuerySession session,
        ChannelDirectory channels,
        CancellationToken ct)
    {
        if (!channels.Has(channelId) && !ChannelBridgeRules.IsBridgeChannelId(channelId))
            return (Refusals.NotFound(), null);

        var account = await session.Query<ChannelAccount>()
            .Where(a => a.OrgId == caller.OrgId && a.PersonId == caller.Id && a.ChannelId == channelId)
            .FirstOrDefaultAsync(ct);
        if (account is null)
            return (Refusals.NotFound(), null);

        return (WolverineContinue.NoProblems, account);
    }

    public static async Task<(ProblemDetails, AgentDefinition?)> ValidateAsync(
        SetChannelDefaultAgentRequest req,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        if (req is null || !AgentId.TryParse(req.AgentId, out var parsed))
            return (Refusals.NotFound(), null);

        var agent = await session.LoadAsync<AgentDefinition>(parsed.Value, ct);
        if (agent is null || agent.OrgId != caller.OrgId)
            return (Refusals.NotFound(), null);
        if (agent.OwnerPersonId is { } owner && owner != caller.Id)
            return (Refusals.NotFound(), null);
        if (agent.IsPersonalExternal)
            return (Refusals.BadRequest(RoomRules.PersonalExternalSharedRoomRefusal), null);
        if (agent.Runtime == AgentRuntimeKind.ExternalAcp && agent.OwnerPersonId is null)
            return (Refusals.BadRequest(Meshstead.Devices.WorkspaceHostAccess.PrivateRoomRefusal), null);

        return (WolverineContinue.NoProblems, agent);
    }

    [WolverinePut("/api/me/channels/{channelId}/default-agent"), EmptyResponse]
    public static async Task Put(
        string channelId,
        SetChannelDefaultAgentRequest req,
        [NotBody] Person caller,
        [NotBody] ChannelAccount account,
        [NotBody] AgentDefinition agent,
        IDocumentSession session,
        CancellationToken ct)
    {
        var roomId = Room.PrivateRoomId(new PersonId(caller.Id), new AgentId(agent.Id));
        var room = await session.LoadAsync<Room>(roomId, ct);
        if (room is null)
        {
            room = new Room
            {
                Id = roomId,
                OrgId = caller.OrgId,
                Kind = RoomKind.Private,
                Name = agent.DisplayName,
                People = [caller.Id],
                Agents = [agent.Id],
            };
            session.Store(room);
        }

        Guid? resumeThreadId = null;
        if (account.AgentActiveThreads.TryGetValue(agent.Id, out var prevTid))
        {
            var prevThread = await session.LoadAsync<ConversationThread>(prevTid, ct);
            if (prevThread is { Closed: false } && prevThread.RoomId == room.Id)
                resumeThreadId = prevThread.Id;
        }

        account.ActiveAgentId = agent.Id;
        account.ActiveRoomId = room.Id;
        account.ActiveThreadId = resumeThreadId;
        session.Store(account);
    }
}
