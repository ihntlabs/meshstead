using System.Security.Claims;
using Marten;
using Meshstead.Agents;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class PrivateRoomEndpoint
{
    /// <summary>Opens (creating on first call) the caller's one private room with this agent.</summary>
    [WolverinePost("/api/agents/{agentId}/private-room")]
    public static async Task<RoomCreated?> Post(string agentId, ClaimsPrincipal user, IDocumentSession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (!AgentId.TryParse(agentId, out var agent)) return null;
        var definition = await session.LoadAsync<AgentDefinition>(agent.Value, ct);
        if (definition is null || definition.CircleId != caller.CircleId) return null;

        var id = Room.PrivateRoomId(new PersonId(caller.Id), agent);
        if (await session.LoadAsync<Room>(id, ct) is null)
        {
            session.Store(new Room
            {
                Id = id,
                CircleId = caller.CircleId,
                Kind = RoomKind.Private,
                Name = definition.DisplayName,
                People = [caller.Id],
                Agents = [agent.Value],
            });
        }
        return new RoomCreated(id);
    }
}
