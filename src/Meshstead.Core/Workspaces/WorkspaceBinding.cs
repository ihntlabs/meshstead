using Marten.Schema;

namespace Meshstead.WorkspaceBindings;

/// <summary>Execution target backing a personal workspace key (<c>p-{personId}-{agentId}</c>).</summary>
public enum WorkspaceTargetKind
{
    ManagedSandbox = 0,
    NodeWorktree = 1,
    NodeDirect = 2,
}

/// <summary>Optional Git checkpoint strategy used on mutating node workspace calls.</summary>
public enum GitCheckpointMode
{
    Off = 0,
    GitStash = 1,
}

/// <summary>
/// Durable binding routing a personal workspace key (<c>p-{personId}-{agentId}</c>)
/// to a paired <c>meshstead-node</c> companion device instead of <c>ManagedSandbox</c>.
/// Absence of a row means the workspace runs in <see cref="WorkspaceTargetKind.ManagedSandbox"/>.
/// </summary>
public sealed class WorkspaceBinding
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string WorkspaceKey { get; set; } = "";
    public WorkspaceTargetKind TargetKind { get; set; }
    public Guid OwnerPersonId { get; set; }
    public Guid DeviceId { get; set; }
    public string RootAlias { get; set; } = "";
    public string? WorktreeBranch { get; set; }
    public GitCheckpointMode GitCheckpointMode { get; set; } = GitCheckpointMode.Off;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    [Version]
    public Guid Version { get; set; }
}
