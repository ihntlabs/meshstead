using Marten.Schema;

namespace Meshstead.WorkspaceBindings;

/// <summary>Execution target backing a personal (<c>p-{personId}-{agentId}</c>) or shared-room (<c>r-{roomId}</c>) workspace key.</summary>
public enum WorkspaceTargetKind
{
    ManagedSandbox = 0,
    NodeWorktree = 1,
    NodeDirect = 2,
    SshHost = 3,
    NodeClone = 4,
}

/// <summary>Optional Git checkpoint strategy used on mutating node workspace calls.</summary>
public enum GitCheckpointMode
{
    Off = 0,
    GitStash = 1,
}

/// <summary>
/// Durable binding routing a personal workspace key (<c>p-{personId}-{agentId}</c>) to a paired personal
/// <c>meshstead-node</c> device or personal <c>SshWorkspaceTarget</c>, or a shared-room workspace key (<c>r-{roomId}</c>)
/// to a headless <c>WorkspaceHost</c> node or org-shared <c>SshWorkspaceTarget</c>, instead of <c>ManagedSandbox</c>.
/// Absence of a row means the workspace runs in <see cref="WorkspaceTargetKind.ManagedSandbox"/>.
/// </summary>
public sealed class WorkspaceBinding
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string WorkspaceKey { get; set; } = "";
    public WorkspaceTargetKind TargetKind { get; set; }
    public Guid OwnerPersonId { get; set; }
    /// <summary>Populated for shared-room (<c>r-*</c>) bindings; <c>null</c> for personal (<c>p-*</c>) bindings.</summary>
    public Guid? RoomId { get; set; }
    public Guid DeviceId { get; set; }
    /// <summary>Populated when <see cref="TargetKind"/> is <see cref="WorkspaceTargetKind.SshHost"/>.</summary>
    public Guid? SshTargetId { get; set; }
    public string RootAlias { get; set; } = "";
    public string? WorktreeBranch { get; set; }
    public GitCheckpointMode GitCheckpointMode { get; set; } = GitCheckpointMode.Off;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    [Version]
    public Guid Version { get; set; }
}
