using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;

namespace Meshstead.Web.Admin;

internal static class RoomRules
{
    public const string PeopleTitle = "Every person must be in this organization.";
    public const string PersonalExternalSharedRoomRefusal = "Personal bridged device agents can only be used in your private 1-on-1 chat.";
    public const string PersonalExternalBoardRefusal = "Personal bridged device agents cannot be assigned to shared work boards.";

    /// <summary>
    /// The org's person ids, as <see cref="CheckPeople"/> wants them: only people with a role this build knows, so a person stored with
    /// another (not in the org) cannot be put in a room.
    /// </summary>
    public static async Task<IReadOnlyList<Guid>> OrgPersonIdsAsync(IQuerySession session, Guid orgId, CancellationToken ct) =>
        (await session.Query<Person>().Where(p => p.OrgId == orgId && p.DisabledAt == null && p.ErasedAt == null).ToListAsync(ct)).Where(p => Enum.IsDefined(p.Role)).Select(p => p.Id).ToList();

    /// <summary>Pure: null when everyone listed is among <paramref name="known"/>, otherwise the 400's title.</summary>
    public static string? CheckPeople(IReadOnlyCollection<Guid> known, IReadOnlyCollection<Guid> people) =>
        people.All(known.Contains) ? null : PeopleTitle;

    public static async Task<string?> CheckPeopleAsync(IQuerySession session, Guid orgId, IReadOnlyCollection<Guid> people, CancellationToken ct) =>
        CheckPeople(await OrgPersonIdsAsync(session, orgId, ct), people);

    public static async Task<string?> CheckAgentsAsync(IQuerySession session, Guid orgId, IReadOnlyCollection<string> agents, CancellationToken ct)
    {
        var known = await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == orgId && a.ArchivedAt == null)
            .ToListAsync(ct);
        var byId = known.ToDictionary(a => a.Id, StringComparer.Ordinal);
        if (!agents.All(byId.ContainsKey))
            return "Every agent must exist in this organization.";
        return agents.Any(id => byId[id].IsPersonalExternal) ? PersonalExternalSharedRoomRefusal : null;
    }

    public static async Task<IReadOnlySet<Guid>> CallerGroupIdsAsync(IQuerySession session, Guid orgId, Guid personId, CancellationToken ct) =>
        (await session.Query<OrgGroup>()
            .Where(g => g.OrgId == orgId && g.Members.Contains(personId))
            .Select(g => g.Id)
            .ToListAsync(ct))
        .ToHashSet();

    public static Task<string?> CheckGroupsAsync(IQuerySession session, Guid orgId, IReadOnlyCollection<Guid> groupIds, CancellationToken ct) =>
        AgentValidation.CheckGroupsAsync(session, orgId, groupIds, ct);

    public static async Task<(int Status, string Title)?> CheckAgentsForCallerAsync(
        IQuerySession session, Person caller, IReadOnlyCollection<string> agents, CancellationToken ct)
    {
        if (agents.Count == 0) return null;
        var orgAgents = await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId)
            .ToListAsync(ct);
        var byId = orgAgents.ToDictionary(a => a.Id, StringComparer.Ordinal);
        if (!agents.All(byId.ContainsKey))
            return (400, "Every agent must exist in this organization.");
        var selected = agents.Select(id => byId[id]).ToList();
        if (selected.Any(a => a.OwnerPersonId is { } owner && owner != caller.Id))
            return (400, "Every agent must exist in this organization.");
        if (selected.Any(a => a.IsPersonalExternal))
            return (400, PersonalExternalSharedRoomRefusal);
        if (caller.Role == OrgRole.Admin) return null;

        var restricted = selected.Where(a => a.GroupIds.Count > 0).ToList();
        if (restricted.Count == 0) return null;

        var callerGroups = await CallerGroupIdsAsync(session, caller.OrgId, caller.Id, ct);
        if (restricted.Any(a => !GroupAccess.CanAccessAgent(a, caller.Id, caller.Role, callerGroups)))
            return (403, "You do not have group access to one or more of the selected agents.");
        return null;
    }
}
