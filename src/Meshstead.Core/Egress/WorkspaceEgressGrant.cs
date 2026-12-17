namespace Meshstead.Egress;

/// <summary>Stored grant scope numbers never change (persisted in Marten JSONB).</summary>
public enum WorkspaceEgressGrantScope
{
    Temporary = 0,
    Workspace = 1,
}

/// <summary>
/// A temporary (e.g. 15-minute) or workspace-persistent outbound domain grant issued by an org admin
/// when the org's workspace network is in <c>allowlist</c> mode.
/// </summary>
public sealed class WorkspaceEgressGrant
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string WorkspaceKey { get; set; } = "";
    public string HostPattern { get; set; } = "";
    public WorkspaceEgressGrantScope Scope { get; set; } = WorkspaceEgressGrantScope.Workspace;
    public Guid GrantedBy { get; set; }
    public DateTimeOffset GrantedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public Guid? ThreadId { get; set; }

    public bool IsActiveAt(DateTimeOffset now) => ExpiresAt is null || ExpiresAt.Value > now;
}
