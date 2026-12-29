using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>
/// Daily reconciliation comparing managed-sandbox workspaces against live rooms, people, stdio MCP servers,
/// and workspace bindings, queueing removal for unknown workspaces only after a persistent grace period.
/// </summary>
[MessageIdentity("meshstead.lifecycle.reconcile-orphaned-workspaces.v1")]
public sealed record ReconcileOrphanedWorkspaces(DateTimeOffset Occurrence)
{
    public const string ScheduleName = "ReconcileOrphanedWorkspaces";
}
