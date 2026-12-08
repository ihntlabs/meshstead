using Marten;
using Meshstead.Agents;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Web.Admin;

/// <summary>
/// The container flag of a workspace key, read in a query session of its own (a singleton: the singleton sandbox client reads it once
/// per request).
/// <para>
/// A per-agent key (<c>p-</c> or legacy <c>r-</c>) names its agent (<see cref="WorkspaceKey.AgentOf"/>), and reads that agent's
/// stored <see cref="AgentDefinition.MachineContainers"/>. A shared room key (<see cref="WorkspaceKey.IsSharedRoom"/>) reads the room's
/// agents and returns true if any of them has <see cref="AgentDefinition.MachineContainers"/>. An agent or room that is not stored reads as
/// off.
/// </para>
/// Off is the safer machine, and a key whose agent is gone never keeps one with containers. Any other key has no flag (null); a
/// store that cannot be read throws, and the request is then not sent (<see cref="MachineHeaderHandler"/>).
/// </summary>
public sealed class MartenMachineFlags(IDocumentStore store) : IMachineFlags
{
    public async Task<bool?> ForKeyAsync(string key, CancellationToken ct)
    {
        if (WorkspaceKey.IsMcp(key)) return false;
        if (WorkspaceKey.IsSharedRoom(key) && WorkspaceKey.RoomOf(key) is { } roomId)
        {
            await using var session = store.QuerySession();
            var room = await session.LoadAsync<Room>(roomId, ct);
            if (room is null || room.Agents.Count == 0) return false;
            var agents = await session.LoadManyAsync<AgentDefinition>(ct, room.Agents);
            return agents.Any(a => a.MachineContainers);
        }
        if (WorkspaceKey.AgentOf(key) is { } agent)
        {
            await using var session = store.QuerySession();
            return (await session.LoadAsync<AgentDefinition>(agent, ct))?.MachineContainers ?? false;
        }
        return null;
    }
}
