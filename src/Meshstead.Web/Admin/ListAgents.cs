using System.Security.Claims;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class ListAgentsEndpoint
{
    [WolverineGet("/api/agents")]
    public static async Task<IReadOnlyList<AgentView>> Get(ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var agents = await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId)
            .OrderBy(a => a.DisplayName)
            .ToListAsync(ct);
        var admin = caller.Role == OrgRole.Admin;
        return agents
            .Select(a => admin ? new AgentView(a.Id, a.DisplayName, a.Soul, a.Provider, a.Model, a.Tools, a.ContextWindow, a.CommandSeconds, string.IsNullOrEmpty(a.Role) ? null : a.Role) : new AgentView(a.Id, a.DisplayName))
            .ToList();
    }
}
