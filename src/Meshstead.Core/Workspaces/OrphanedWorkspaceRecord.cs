using Marten.Schema;

namespace Meshstead.WorkspaceBindings;

/// <summary>
/// Grace-period tracking record for a managed-sandbox workspace key that no longer matches a live room, person,
/// stdio MCP server, or <see cref="Meshstead.WorkspaceBindings.WorkspaceBinding"/>.
/// Records intentionally omit <c>ThreadId</c>, <c>RoomId</c>, and <c>PersonId</c> foreign keys and self-clean on
/// the next reconciliation tick once the workspace disappears from the sandbox or becomes live again.
/// </summary>
public sealed class OrphanedWorkspaceRecord
{
    public string Id { get; set; } = "";
    public DateTimeOffset FirstSeenUnknownAt { get; set; }
    public DateTimeOffset LastSeenUnknownAt { get; set; }
    public DateTimeOffset? RemovalQueuedAt { get; set; }

    [Version]
    public Guid Version { get; set; }
}
