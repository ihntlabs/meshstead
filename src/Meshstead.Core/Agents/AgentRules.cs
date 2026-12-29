using System.Diagnostics.CodeAnalysis;

namespace Meshstead.Agents;

/// <summary>Shared active-state predicates for agents.</summary>
public static class AgentRules
{
    public static bool CanRun([NotNullWhen(true)] AgentDefinition? agent, Guid orgId) =>
        agent is not null && agent.OrgId == orgId && agent.ArchivedAt is null;
}
