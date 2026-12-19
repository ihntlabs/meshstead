using Meshstead.Agents;

namespace Meshstead.Orgs;

/// <summary>Shared group-based access control checks for agents.</summary>
public static class GroupAccess
{
    /// <summary>
    /// Whether a person identified by <paramref name="callerId"/> with <paramref name="callerRole"/> and <paramref name="callerGroupIds"/>
    /// may access <paramref name="agent"/>. Personal owned agents (<see cref="AgentDefinition.OwnerPersonId"/>) are strictly visible to
    /// their owner alone — never to other members or other Org Admins.
    /// </summary>
    public static bool CanAccessAgent(AgentDefinition agent, Guid callerId, OrgRole callerRole, IReadOnlySet<Guid> callerGroupIds)
    {
        if (agent.OwnerPersonId is { } owner) return owner == callerId;
        return callerRole == OrgRole.Admin
            || agent.GroupIds.Count == 0
            || agent.GroupIds.Any(callerGroupIds.Contains);
    }

    /// <summary>
    /// Whether <paramref name="person"/> in <paramref name="org"/> may access <paramref name="agent"/>.
    /// Personal owned agents (<see cref="AgentDefinition.OwnerPersonId"/>) are strictly visible to their owner alone —
    /// never to other members or other Org Admins.
    /// </summary>
    public static bool CanAccessAgent(AgentDefinition agent, PersonId person, OrgSnapshot org)
    {
        if (agent.OwnerPersonId is { } owner) return owner == person.Value;
        if (!org.People.TryGetValue(person, out var role)) return false;
        if (role == OrgRole.Admin || agent.GroupIds.Count == 0) return true;
        if (org.GroupMembers is null) return false;
        return agent.GroupIds.Any(gid => org.GroupMembers.TryGetValue(gid, out var members) && members.Contains(person));
    }
}
