using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class PrivateRoomEndpoint
{
    /// <summary>
    /// Opens (creating on first call) the caller's one private room with this agent. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>; a bodyless POST, so the attribute is what keeps it from being read as the body). Its load of
    /// the agent and its empty 404 are plan Task 2.4's (<c>[Entity]</c>), not changed here.
    /// </summary>
    [WolverinePost("/api/agents/{agentId}/private-room")]
    public static async Task<RoomCreated?> Post(string agentId, [NotBody] Person caller, IDocumentSession session, CancellationToken ct)
    {
        if (!AgentId.TryParse(agentId, out var agent)) return null;
        var definition = await session.LoadAsync<AgentDefinition>(agent.Value, ct);
        if (definition is null || definition.OrgId != caller.OrgId) return null;

        var id = Room.PrivateRoomId(new PersonId(caller.Id), agent);
        if (await session.LoadAsync<Room>(id, ct) is null)
        {
            session.Store(new Room
            {
                Id = id,
                OrgId = caller.OrgId,
                Kind = RoomKind.Private,
                Name = definition.DisplayName,
                People = [caller.Id],
                Agents = [agent.Value],
            });
        }
        return new RoomCreated(id);
    }
}
