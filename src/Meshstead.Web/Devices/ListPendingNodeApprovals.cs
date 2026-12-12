using Meshstead.Orgs;
using Wolverine.Http;

namespace Meshstead.Web.Devices;

public static class ListPendingNodeApprovalsEndpoint
{
    [WolverineGet("/api/me/devices/pending-approvals")]
    public static IReadOnlyList<NodeApprovalBannerView> Get(
        [NotBody] Person caller,
        Guid? threadId,
        NodeConnectionRegistry registry) =>
        registry.ListAwaitingApprovals(caller.OrgId, caller.Id, threadId)
            .Select(s => new NodeApprovalBannerView(
                s.ThreadId,
                s.TurnId,
                s.DeviceId,
                s.DeviceName,
                s.CallKey,
                s.Tool,
                s.Summary,
                s.State,
                s.ApprovalId))
            .ToList();
}
