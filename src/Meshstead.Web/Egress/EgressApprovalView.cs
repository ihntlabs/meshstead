using Meshstead.Egress;

namespace Meshstead.Web.Egress;

public sealed record EgressApprovalRequestView(
    Guid Id,
    Guid ThreadId,
    string WorkspaceKey,
    string Agent,
    IReadOnlyList<string> Hosts,
    string Status,
    bool CanDecide,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DecidedAt)
{
    public static EgressApprovalRequestView Of(EgressApprovalRequest req, bool canDecide) => new(
        req.Id,
        req.ThreadId,
        req.WorkspaceKey,
        req.Agent,
        req.Hosts,
        EgressApprovalRules.ToWireStatus(req.Status),
        canDecide,
        req.CreatedAt,
        req.DecidedAt);
}
