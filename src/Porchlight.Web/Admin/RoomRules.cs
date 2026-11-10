using Marten;
using Porchlight.Agents;
using Porchlight.Circles;

namespace Porchlight.Web.Admin;

internal static class RoomRules
{
    public static async Task<string?> CheckPeopleAsync(IQuerySession session, Guid circleId, IReadOnlyCollection<Guid> people, CancellationToken ct)
    {
        var known = await session.Query<Person>().Where(p => p.CircleId == circleId).Select(p => p.Id).ToListAsync(ct);
        return people.All(known.Contains) ? null : "Every person must be in this circle.";
    }

    public static async Task<string?> CheckAgentsAsync(IQuerySession session, Guid circleId, IReadOnlyCollection<string> agents, CancellationToken ct)
    {
        var known = await session.Query<AgentDefinition>().Where(a => a.CircleId == circleId).Select(a => a.Id).ToListAsync(ct);
        return agents.All(known.Contains) ? null : "Every agent must exist in this circle.";
    }
}
