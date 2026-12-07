using Meshstead.Agents;
using Meshstead.Orgs;

namespace Meshstead.Memories;

/// <summary>
/// Pure access-control helpers for <see cref="AgentMemoryScope.Shared"/> memories.
/// <see cref="VisibilityPolicy.CanSee"/> continues to return <c>false</c> for <see cref="ScopeKind.Agent"/>;
/// <see cref="MemoryStore"/> and <see cref="LearnedStore"/> enforce shared agent memory access here.
/// </summary>
public static class AgentMemoryAccess
{
    /// <summary>
    /// Whether <paramref name="viewer"/> in <paramref name="org"/> may read shared memories belonging to <paramref name="agent"/>.
    /// Requires <paramref name="viewer"/> to belong to the org, <paramref name="agent"/> to have
    /// <see cref="AgentMemoryScope.Shared"/>, and group access (<c>GroupIds.Count == 0</c>, Admin, or member of at least one group).
    /// </summary>
    public static bool CanAccess(PersonId viewer, AgentDefinition agent, OrgSnapshot org) =>
        agent.MemoryScope == AgentMemoryScope.Shared
        && GroupAccess.CanAccessAgent(agent, viewer, org);

    /// <summary>
    /// Whether every person in the non-empty <paramref name="audience"/> may access shared memories of <paramref name="agent"/>.
    /// </summary>
    public static bool UsableForAudience(IReadOnlySet<PersonId> audience, AgentDefinition? agent, OrgSnapshot org) =>
        agent is not null
        && audience.Count > 0
        && audience.All(p => CanAccess(p, agent, org));

    /// <summary>
    /// Whether a turn with <paramref name="agent"/> should write saved or learned memories into the shared agent scope
    /// rather than the conversation's person/room scope.
    /// </summary>
    public static bool ShouldWriteShared(AgentDefinition? agent, bool isPrivateChat) =>
        agent is { MemoryScope: AgentMemoryScope.Shared }
        && (!isPrivateChat || !agent.ExcludePrivateChatsFromSharedMemory);
}
