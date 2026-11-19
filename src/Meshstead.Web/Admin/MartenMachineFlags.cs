using Marten;
using Meshstead.Agents;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Web.Admin;

/// <summary>
/// The container flag of a person's workspace key (<c>p-</c>): the stored <see cref="AgentDefinition.MachineContainers"/> of the agent
/// the key names (<see cref="WorkspaceKey.AgentOf"/>), read in a query session of its own (a singleton: the singleton sandbox client
/// reads it once per request). An agent that is not stored (the store answered, and has none) reads as off: the safer machine, and a key
/// for an agent that is gone never keeps one with containers. Any other key has no flag (null); a store that cannot be read throws, and the
/// request is then not sent (<see cref="MachineHeaderHandler"/>).
/// </summary>
public sealed class MartenMachineFlags(IDocumentStore store) : IMachineFlags
{
    public async Task<bool?> ForKeyAsync(string key, CancellationToken ct)
    {
        if (WorkspaceKey.AgentOf(key) is not { } agent) return null;
        await using var session = store.QuerySession();
        return (await session.LoadAsync<AgentDefinition>(agent, ct))?.MachineContainers ?? false;
    }
}
