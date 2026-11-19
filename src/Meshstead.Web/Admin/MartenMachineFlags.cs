using Marten;
using Meshstead.Agents;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Web.Admin;

/// <summary>
/// The container flag of a person's workspace key (<c>p-</c>): the stored <see cref="AgentDefinition.MachineContainers"/> of the agent
/// the key names (<see cref="WorkspaceKey.AgentOf"/>), read in a query session of its own (a singleton: the singleton sandbox client
/// reads it once per request). Any other key, and an agent that is not stored, have no flag (null); a store that cannot be read throws.
/// </summary>
public sealed class MartenMachineFlags(IDocumentStore store) : IMachineFlags
{
    public async Task<bool?> ForKeyAsync(string key, CancellationToken ct)
    {
        if (WorkspaceKey.AgentOf(key) is not { } agent) return null;
        await using var session = store.QuerySession();
        return (await session.LoadAsync<AgentDefinition>(agent, ct))?.MachineContainers;
    }
}
