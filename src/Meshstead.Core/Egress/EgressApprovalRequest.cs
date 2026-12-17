namespace Meshstead.Egress;

/// <summary>Stored status numbers never change (persisted in Marten JSONB).</summary>
public enum EgressApprovalStatus
{
    Pending = 0,
    ApprovedOnce = 1,
    ApprovedWorkspace = 2,
    Denied = 3,
}

/// <summary>
/// An inline chat card created when a command's outbound request is blocked by the org's strict workspace network allow-list.
/// Org admins can approve once (15 minutes), approve for the workspace, or deny.
/// </summary>
public sealed class EgressApprovalRequest
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid RoomId { get; set; }
    public Guid ThreadId { get; set; }
    public string WorkspaceKey { get; set; } = "";
    public string Agent { get; set; } = "";
    public Guid RequestedBy { get; set; }
    public List<string> Hosts { get; set; } = [];
    public EgressApprovalStatus Status { get; set; } = EgressApprovalStatus.Pending;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public Guid? DecidedBy { get; set; }
}

public static class EgressApprovalRules
{
    public const int MaxHosts = 5;
    public static readonly TimeSpan OnceDuration = TimeSpan.FromMinutes(15);

    public static string ToWireStatus(EgressApprovalStatus status) => status switch
    {
        EgressApprovalStatus.Pending => "pending",
        EgressApprovalStatus.ApprovedOnce => "approved_once",
        EgressApprovalStatus.ApprovedWorkspace => "approved_workspace",
        EgressApprovalStatus.Denied => "denied",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };
}
