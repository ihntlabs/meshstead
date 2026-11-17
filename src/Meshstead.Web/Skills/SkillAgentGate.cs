using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;

namespace Meshstead.Web.Skills;

/// <summary>
/// The gate of the routes that read one agent's skills: the agent the route names, when it is an agent of the caller's org. An id that
/// could name no agent, an agent of another org and no agent at all read alike (null), and the loader answers each with the fixed 404.
/// It reads the agent and nothing else.
/// </summary>
internal static class SkillAgentGate
{
    public static async Task<AgentId?> OfCallersOrgAsync(IQuerySession session, string agentId, Person caller, CancellationToken ct)
    {
        if (!AgentId.TryParse(agentId, out var id)) return null;
        var agent = await session.LoadAsync<AgentDefinition>(id.Value, ct);
        return agent is not null && agent.OrgId == caller.OrgId ? id : null;
    }
}
