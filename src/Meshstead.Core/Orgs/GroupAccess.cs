using Meshstead.Agents;

namespace Meshstead.Orgs;

/// <summary>Shared group-based access control checks for agents.</summary>
public static class GroupAccess
{
    /// <summary>
    /// Whether a person with <paramref name="callerRole"/> and <paramref name="callerGroupIds"/> may access <paramref name="agent"/>.
    /// Admins and org-wide agents (<c>GroupIds.Count == 0</c>) are always allowed.
    /// </summary>
    public static bool CanAccessAgent(AgentDefinition agent, OrgRole callerRole, IReadOnlySet<Guid> callerGroupIds) =>
        callerRole == OrgRole.Admin
        || agent.GroupIds.Count == 0
        || agent.GroupIds.Any(callerGroupIds.Contains);

    /// <summary>
    /// Whether <paramref name="person"/> in <paramref name="org"/> may access <paramref name="agent"/>.
    /// Admins and org-wide agents (<c>GroupIds.Count == 0</c>) are always allowed.
    /// </summary>
    public static bool CanAccessAgent(AgentDefinition agent, PersonId person, OrgSnapshot org)
    {
        if (!org.People.TryGetValue(person, out var role)) return false;
        if (role == OrgRole.Admin || agent.GroupIds.Count == 0) return true;
        if (org.GroupMembers is null) return false;
        return agent.GroupIds.Any(gid => org.GroupMembers.TryGetValue(gid, out var members) && members.Contains(person));
    }
}
