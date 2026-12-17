using Marten;

namespace Meshstead.Egress;

/// <summary>
/// The sole reader of <see cref="EgressApprovalRequest"/> documents (enforced by <c>ReadPathTests</c>).
/// </summary>
public sealed class EgressApprovalRequestStore
{
    public Task<EgressApprovalRequest?> FindByIdAsync(IQuerySession session, Guid id, CancellationToken ct) =>
        session.LoadAsync<EgressApprovalRequest>(id, ct);

    public async Task<IReadOnlyList<EgressApprovalRequest>> ListForThreadAsync(
        IQuerySession session,
        Guid orgId,
        Guid threadId,
        CancellationToken ct)
    {
        var all = await session.Query<EgressApprovalRequest>()
            .Where(r => r.OrgId == orgId && r.ThreadId == threadId)
            .ToListAsync(ct);
        return [.. all.OrderBy(r => r.CreatedAt)];
    }

    public async Task<EgressApprovalRequest?> FindPendingMatchAsync(
        IQuerySession session,
        Guid orgId,
        Guid threadId,
        string workspaceKey,
        IReadOnlyList<string> sortedHosts,
        CancellationToken ct)
    {
        var threadRequests = await session.Query<EgressApprovalRequest>()
            .Where(r => r.OrgId == orgId && r.ThreadId == threadId)
            .ToListAsync(ct);
        return threadRequests.FirstOrDefault(r =>
            r.Status == EgressApprovalStatus.Pending
            && string.Equals(r.WorkspaceKey, workspaceKey, StringComparison.Ordinal)
            && r.Hosts.SequenceEqual(sortedHosts, StringComparer.Ordinal));
    }
}
