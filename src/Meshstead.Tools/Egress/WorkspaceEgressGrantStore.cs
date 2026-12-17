using Marten;

namespace Meshstead.Egress;

/// <summary>
/// The sole reader of <see cref="WorkspaceEgressGrant"/> documents (enforced by <c>ReadPathTests</c>).
/// </summary>
public sealed class WorkspaceEgressGrantStore
{
    public Task<WorkspaceEgressGrant?> FindByIdAsync(IQuerySession session, Guid id, CancellationToken ct) =>
        session.LoadAsync<WorkspaceEgressGrant>(id, ct);

    public async Task<IReadOnlyList<WorkspaceEgressGrant>> ListActiveForWorkspaceAsync(
        IQuerySession session,
        OrgId org,
        string workspaceKey,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var all = await session.Query<WorkspaceEgressGrant>()
            .Where(g => g.OrgId == org.Value && g.WorkspaceKey == workspaceKey)
            .ToListAsync(ct);
        return [.. all.Where(g => g.IsActiveAt(now))];
    }

    public async Task<IReadOnlyList<WorkspaceEgressGrant>> ListActiveForOrgAsync(
        IQuerySession session,
        OrgId org,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var all = await session.Query<WorkspaceEgressGrant>()
            .Where(g => g.OrgId == org.Value)
            .ToListAsync(ct);
        return [.. all.Where(g => g.IsActiveAt(now)).OrderByDescending(g => g.GrantedAt)];
    }
}
