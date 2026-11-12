using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;

namespace Meshstead.Web.Admin;

internal static class RoomRules
{
    public static async Task<string?> CheckPeopleAsync(IQuerySession session, Guid orgId, IReadOnlyCollection<Guid> people, CancellationToken ct)
    {
        var known = await session.Query<Person>().Where(p => p.OrgId == orgId).Select(p => p.Id).ToListAsync(ct);
        return people.All(known.Contains) ? null : "Every person must be in this organization.";
    }

    public static async Task<string?> CheckAgentsAsync(IQuerySession session, Guid orgId, IReadOnlyCollection<string> agents, CancellationToken ct)
    {
        var known = await session.Query<AgentDefinition>().Where(a => a.OrgId == orgId).Select(a => a.Id).ToListAsync(ct);
        return agents.All(known.Contains) ? null : "Every agent must exist in this organization.";
    }
}
