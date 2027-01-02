using Marten;
using Meshstead.Agents;
using Meshstead.Channels;
using Meshstead.Connections;
using Meshstead.Egress;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Tools;
using Wolverine.Marten;

namespace Meshstead.Web.Lifecycle;

public sealed record SweepExpiredRecordsLoaded(
    IReadOnlyList<Organization> Orgs,
    IReadOnlyList<PendingOAuthRevocation> ExpiredRevocations);

/// <summary>
/// Daily retention sweep for operational records and offloaded tool-output artifacts that outlive their active window.
/// Idempotent: deleting rows that are already gone is a no-op.
/// </summary>
public static class SweepExpiredRecordsHandler
{
    public static readonly TimeSpan DeliveryRetention = TimeSpan.FromDays(30);
    public static readonly TimeSpan EgressApprovalRetention = TimeSpan.FromDays(90);
    public static readonly TimeSpan ExpiredGrantGrace = TimeSpan.FromDays(1);
    public static readonly TimeSpan BackgroundWatchRetention = TimeSpan.FromDays(7);
    public static readonly TimeSpan TokenRetention = TimeSpan.FromDays(30);
    public static readonly TimeSpan TurnLeaseRetention = TimeSpan.FromDays(1);
    public static readonly TimeSpan OAuthRevocationRetention = TimeSpan.FromDays(7);
    public static readonly TimeSpan OllamaPullTerminalRetention = TimeSpan.FromDays(7);
    public static readonly TimeSpan OllamaPullStaleActiveRetention = TimeSpan.FromHours(6);

    public static async Task<SweepExpiredRecordsLoaded> LoadAsync(
        SweepExpiredRecords m,
        IQuerySession session,
        OAuthRevocationStore revocations,
        CancellationToken ct)
    {
        var orgs = await session.Query<Organization>().ToListAsync(ct);
        var expiredRevocations = await revocations.ListExpiredAsync(m.Occurrence - OAuthRevocationRetention, ct);
        return new SweepExpiredRecordsLoaded(orgs, expiredRevocations);
    }

    public static IEnumerable<IMartenOp> Handle(SweepExpiredRecords m, SweepExpiredRecordsLoaded loaded)
    {
        var orgs = loaded.Orgs;
        var now = m.Occurrence;
        var deliveryCutoff = now - DeliveryRetention;
        var egressApprovalCutoff = now - EgressApprovalRetention;
        var expiredGrantCutoff = now - ExpiredGrantGrace;
        var watchCutoff = now - BackgroundWatchRetention;
        var tokenCutoff = now - TokenRetention;
        var turnLeaseCutoff = now - TurnLeaseRetention;
        var ollamaPullTerminalCutoff = now - OllamaPullTerminalRetention;
        var ollamaPullActiveCutoff = now - OllamaPullStaleActiveRetention;

        var ops = new List<IMartenOp>
        {
            MartenOps.DeleteWhere<Meshstead.Delivery.Delivery>(d => d.CreatedAt <= deliveryCutoff),
            MartenOps.DeleteWhere<ChannelApprovalAction>(a => a.ExpiresAt <= now),
            MartenOps.DeleteWhere<EgressApprovalRequest>(r => r.Status != EgressApprovalStatus.Pending && r.DecidedAt != null && r.DecidedAt <= egressApprovalCutoff),
            MartenOps.DeleteWhere<WorkspaceEgressGrant>(g => g.ExpiresAt != null && g.ExpiresAt <= expiredGrantCutoff),
            MartenOps.DeleteWhere<BackgroundProcessWatch>(w => w.Status != BackgroundProcessWatchStatus.Watching && w.CompletedAt != null && w.CompletedAt <= watchCutoff),
            MartenOps.DeleteWhere<Invite>(i => (i.UsedAt != null && i.UsedAt <= tokenCutoff) || i.ExpiresAt <= tokenCutoff),
            MartenOps.DeleteWhere<ChannelLinkCode>(c => (c.UsedAt != null && c.UsedAt <= tokenCutoff) || c.ExpiresAt <= tokenCutoff),
            MartenOps.DeleteWhere<EmailVerificationToken>(t => (t.UsedAt != null && t.UsedAt <= tokenCutoff) || t.ExpiresAt <= tokenCutoff),
            MartenOps.DeleteWhere<TurnLeaseRecord>(l => l.UpdatedAt <= turnLeaseCutoff),
            MartenOps.DeleteWhere<OllamaModelPull>(p =>
                ((p.Status != OllamaModelPullStatus.Queued && p.Status != OllamaModelPullStatus.Running) && p.UpdatedAt <= ollamaPullTerminalCutoff)
                || ((p.Status == OllamaModelPullStatus.Queued || p.Status == OllamaModelPullStatus.Running) && p.UpdatedAt <= ollamaPullActiveCutoff)),
        };
        ops.AddRange(OAuthRevocationStore.DeleteOps(loaded.ExpiredRevocations));

        var knownOrgIds = orgs.Select(o => o.Id).ToArray();
        foreach (var org in orgs)
        {
            var orgId = org.Id;
            var days = org.ToolOutputRetentionDays ?? Organization.DefaultToolOutputRetentionDays;
            if (days > 0)
            {
                var cutoff = now - TimeSpan.FromDays(days);
                ops.Add(MartenOps.DeleteWhere<Artifact>(a => a.OrgId == orgId && a.CreatedAt <= cutoff));
            }

            if ((org.AuditRetentionDays ?? Organization.DefaultAuditRetentionDays) is > 0 and var auditDays)
            {
                var auditCutoff = now - TimeSpan.FromDays(auditDays);
                ops.Add(MartenOps.DeleteWhere<OrgAudit>(a => a.OrgId == orgId && a.At <= auditCutoff));
                ops.Add(MartenOps.DeleteWhere<RoomAudit>(a => a.OrgId == orgId && a.At <= auditCutoff));
                ops.Add(MartenOps.DeleteWhere<AgentAudit>(a => a.OrgId == orgId && a.At <= auditCutoff));
                ops.Add(MartenOps.DeleteWhere<DestinationAudit>(a => a.OrgId == orgId && a.At <= auditCutoff));
            }
        }

        var defaultCutoff = now - TimeSpan.FromDays(Organization.DefaultToolOutputRetentionDays);
        if (knownOrgIds.Length == 0)
        {
            ops.Add(MartenOps.DeleteWhere<Artifact>(a => a.CreatedAt <= defaultCutoff));
        }
        else
        {
            ops.Add(MartenOps.DeleteWhere<Artifact>(a => !a.OrgId.IsOneOf(knownOrgIds) && a.CreatedAt <= defaultCutoff));
        }

        return ops;
    }
}
