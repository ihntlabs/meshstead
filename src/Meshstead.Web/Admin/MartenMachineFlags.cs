using Marten;
using Meshstead.Agents;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Web.Admin;

/// <summary>
/// The container flag of a workspace key, read in a query session of its own (a singleton: the singleton sandbox client reads it once
/// per request).
/// <para>
/// Every kept workspace key (<c>p-</c> or <c>r-</c>) names its agent (<see cref="WorkspaceKey.AgentOf"/>), and reads that agent's
/// stored <see cref="AgentDefinition.MachineContainers"/>. An agent that is not stored (the store answered, and has none) reads as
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
        if (WorkspaceKey.AgentOf(key) is { } agent)
        {
            await using var session = store.QuerySession();
            return (await session.LoadAsync<AgentDefinition>(agent, ct))?.MachineContainers ?? false;
        }
        return null;
    }
}
