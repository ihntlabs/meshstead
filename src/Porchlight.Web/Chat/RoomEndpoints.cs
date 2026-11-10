using System.Security.Claims;
using Marten;
using Porchlight.Agents;
using Porchlight.Rooms;
using Porchlight.Web.Auth;
using Wolverine.Http;

namespace Porchlight.Web.Chat;

public sealed record RoomView(Guid Id, RoomKind Kind, string Name, List<string> Agents, List<Guid> People, string DefaultAgent);
public sealed record RoomCreated(Guid RoomId);

public static class ListRoomsEndpoint
{
    [WolverineGet("/api/rooms")]
    public static async Task<IReadOnlyList<RoomView>> Get(ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var rooms = await session.Query<Room>()
            .Where(r => r.CircleId == caller.CircleId && r.People.Contains(caller.Id))
            .OrderBy(r => r.Name)
            .ToListAsync(ct);
        return rooms.Select(r => new RoomView(r.Id, r.Kind, r.Name, r.Agents, r.People, r.DefaultAgent)).ToList();
    }
}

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
                DefaultAgent = agent.Value,
            });
        }
        return new RoomCreated(id);
    }
}
