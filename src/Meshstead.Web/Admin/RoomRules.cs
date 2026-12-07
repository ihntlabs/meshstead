using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;

namespace Meshstead.Web.Admin;

internal static class RoomRules
{
    public const string PeopleTitle = "Every person must be in this organization.";

    /// <summary>
    /// The org's person ids, as <see cref="CheckPeople"/> wants them: only people with a role this build knows, so a person stored with
    /// another (not in the org) cannot be put in a room.
    /// </summary>
    public static async Task<IReadOnlyList<Guid>> OrgPersonIdsAsync(IQuerySession session, Guid orgId, CancellationToken ct) =>
        (await session.Query<Person>().Where(p => p.OrgId == orgId && p.DisabledAt == null).ToListAsync(ct)).Where(p => Enum.IsDefined(p.Role)).Select(p => p.Id).ToList();

    /// <summary>Pure: null when everyone listed is among <paramref name="known"/>, otherwise the 400's title.</summary>
    public static string? CheckPeople(IReadOnlyCollection<Guid> known, IReadOnlyCollection<Guid> people) =>
        people.All(known.Contains) ? null : PeopleTitle;

    public static async Task<string?> CheckPeopleAsync(IQuerySession session, Guid orgId, IReadOnlyCollection<Guid> people, CancellationToken ct) =>
        CheckPeople(await OrgPersonIdsAsync(session, orgId, ct), people);

    public static async Task<string?> CheckAgentsAsync(IQuerySession session, Guid orgId, IReadOnlyCollection<string> agents, CancellationToken ct)
    {
        var known = await session.Query<AgentDefinition>().Where(a => a.OrgId == orgId && a.ArchivedAt == null).Select(a => a.Id).ToListAsync(ct);
        return agents.All(known.Contains) ? null : "Every agent must exist in this organization.";
    }
}
