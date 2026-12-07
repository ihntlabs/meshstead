using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class ListAgentsEndpoint
{
    /// <summary>
    /// The org's agents, by name: an admin sees each one's settings, anyone else its id and name. The caller is the caller
    /// middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    [WolverineGet("/api/agents")]
    public static async Task<IReadOnlyList<AgentView>> Get([NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var agents = await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId && a.ArchivedAt == null)
            .OrderBy(a => a.DisplayName)
            .ToListAsync(ct);
        var admin = caller.Role == OrgRole.Admin;
        return agents
            .Select(a => admin ? new AgentView(a.Id, a.DisplayName, a.Soul, a.Provider, a.Model, a.Tools, a.ContextWindow, a.CommandSeconds, string.IsNullOrEmpty(a.Role) ? null : a.Role, a.MachineContainers, !a.SkillReviewOff, !a.MemoryLearningOff, [.. a.Fallbacks], string.IsNullOrEmpty(a.TtsVoice) ? null : a.TtsVoice) : new AgentView(a.Id, a.DisplayName))
            .ToList();
    }
}
