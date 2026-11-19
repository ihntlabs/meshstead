using Marten;
using Meshstead.Agents;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Web.Admin;

/// <summary>
/// The container flag of a workspace key, read in a query session of its own (a singleton: the singleton sandbox client reads it once
/// per request).
/// <list type="bullet">
/// <item>A person's key (<c>p-</c>): the stored <see cref="AgentDefinition.MachineContainers"/> of the agent the key names
/// (<see cref="WorkspaceKey.AgentOf"/>). An agent that is not stored (the store answered, and has none) reads as off.</item>
/// <item>A room's key (<c>r-</c>): on when any agent the room lists (<see cref="Room.Agents"/>), of the room's own org, has it: one load of
/// the room and one query over its agents. A room that is not stored, or lists no such agent, reads as off.</item>
/// </list>
/// Off is the safer machine, and a key whose agent or room is gone never keeps one with containers. Any other key has no flag (null); a
/// store that cannot be read throws, and the request is then not sent (<see cref="MachineHeaderHandler"/>).
/// </summary>
public sealed class MartenMachineFlags(IDocumentStore store) : IMachineFlags
{
    public async Task<bool?> ForKeyAsync(string key, CancellationToken ct)
    {
        if (WorkspaceKey.AgentOf(key) is { } agent)
        {
            await using var session = store.QuerySession();
            return (await session.LoadAsync<AgentDefinition>(agent, ct))?.MachineContainers ?? false;
        }
        if (WorkspaceKey.RoomOf(key) is { } roomId)
        {
            await using var session = store.QuerySession();
            if (await session.LoadAsync<Room>(roomId, ct) is not { } room || room.Agents.Count == 0) return false;
            var agents = room.Agents.ToArray();
            return await session.Query<AgentDefinition>().AnyAsync(a => a.OrgId == room.OrgId && a.MachineContainers && a.Id.IsOneOf(agents), ct);
        }
        return null;
    }
}
