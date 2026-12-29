using Marten;
using Meshstead.Sandbox.Protocol;
using Wolverine.Marten;

namespace Meshstead.WorkspaceBindings;

/// <summary>
/// Sole reader and write-op builder for <see cref="WorkspaceBinding"/> documents (enforced by <c>ReadPathTests</c>),
/// scoping lookups by organization, owner, room, device, and workspace key.
/// </summary>
public sealed class WorkspaceBindingStore(IQuerySession session)
{
    public const string UniqueIndex = "uidx_workspace_binding_org_key";

    public async Task<WorkspaceBinding?> GetByWorkspaceKeyAsync(string workspaceKey, CancellationToken ct)
    {
        if (WorkspaceKey.PersonOf(workspaceKey) is { } ownerPersonId)
        {
            return await session.Query<WorkspaceBinding>()
                .FirstOrDefaultAsync(b => b.WorkspaceKey == workspaceKey && b.OwnerPersonId == ownerPersonId, ct);
        }

        if (WorkspaceKey.RoomOf(workspaceKey) is { } roomId)
        {
            return await session.Query<WorkspaceBinding>()
                .FirstOrDefaultAsync(b => b.WorkspaceKey == workspaceKey && b.RoomId == roomId, ct);
        }

        return null;
    }

    public Task<WorkspaceBinding?> GetForRoomAsync(Guid orgId, Guid roomId, CancellationToken ct) =>
        GetAsync(orgId, WorkspaceKey.ForRoom(roomId), ct);

    public Task<WorkspaceBinding?> GetAsync(Guid orgId, string workspaceKey, CancellationToken ct) =>
        session.Query<WorkspaceBinding>()
            .FirstOrDefaultAsync(b => b.OrgId == orgId && b.WorkspaceKey == workspaceKey, ct);

    public async Task<IReadOnlyList<WorkspaceBinding>> ListByDeviceAsync(Guid orgId, Guid deviceId, CancellationToken ct)
    {
        var list = await session.Query<WorkspaceBinding>()
            .Where(b => b.OrgId == orgId && b.DeviceId == deviceId)
            .OrderBy(b => b.WorkspaceKey)
            .ToListAsync(ct);
        return list;
    }

    public async Task<IReadOnlyList<WorkspaceBinding>> ListByOwnerAsync(Guid orgId, Guid ownerPersonId, CancellationToken ct)
    {
        var list = await session.Query<WorkspaceBinding>()
            .Where(b => b.OrgId == orgId && b.OwnerPersonId == ownerPersonId)
            .OrderBy(b => b.WorkspaceKey)
            .ToListAsync(ct);
        return list;
    }

    public async Task<IReadOnlyList<WorkspaceBinding>> ListDirectByOrgAsync(Guid orgId, CancellationToken ct)
    {
        var list = await session.Query<WorkspaceBinding>()
            .Where(b => b.OrgId == orgId && b.TargetKind == WorkspaceTargetKind.NodeDirect)
            .OrderBy(b => b.WorkspaceKey)
            .ToListAsync(ct);
        return list;
    }

    public async Task<IReadOnlyList<WorkspaceBinding>> ListBySshTargetAsync(Guid orgId, Guid sshTargetId, CancellationToken ct)
    {
        var list = await session.Query<WorkspaceBinding>()
            .Where(b => b.OrgId == orgId && b.TargetKind == WorkspaceTargetKind.SshHost && b.SshTargetId == sshTargetId)
            .OrderBy(b => b.WorkspaceKey)
            .ToListAsync(ct);
        return list;
    }

    public async Task<IReadOnlyList<WorkspaceBinding>> ListSshByOrgAsync(Guid orgId, CancellationToken ct)
    {
        var list = await session.Query<WorkspaceBinding>()
            .Where(b => b.OrgId == orgId && b.TargetKind == WorkspaceTargetKind.SshHost)
            .OrderBy(b => b.WorkspaceKey)
            .ToListAsync(ct);
        return list;
    }

    public async Task<IReadOnlyList<WorkspaceBinding>> ListPersonalSshByOrgAsync(Guid orgId, CancellationToken ct)
    {
        var list = await session.Query<WorkspaceBinding>()
            .Where(b => b.OrgId == orgId && b.TargetKind == WorkspaceTargetKind.SshHost && b.RoomId == null)
            .OrderBy(b => b.WorkspaceKey)
            .ToListAsync(ct);
        return list;
    }

    public async Task<IReadOnlyList<WorkspaceBinding>> ListByAgentSuffixAsync(Guid orgId, string agentId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(agentId))
            return [];

        var suffix = "-" + agentId;
        var candidates = await session.Query<WorkspaceBinding>()
            .Where(b => b.OrgId == orgId && b.WorkspaceKey.EndsWith(suffix))
            .OrderBy(b => b.WorkspaceKey)
            .ToListAsync(ct);

        // Guard against partial suffix collisions (e.g. "bot" vs "my-bot").
        return [.. candidates.Where(b => string.Equals(WorkspaceKey.AgentOf(b.WorkspaceKey), agentId, StringComparison.Ordinal))];
    }

    /// <summary>
    /// Builds an insert-or-update <see cref="IMartenOp"/> preserving <see cref="WorkspaceBinding.Id"/>,
    /// <see cref="WorkspaceBinding.Version"/>, and <see cref="WorkspaceBinding.CreatedAt"/> when a binding
    /// already exists for <c>(OrgId, WorkspaceKey)</c>. Never emits delete+insert on the same ID.
    /// </summary>
    public static async Task<IMartenOp> SaveOpAsync(
        IQuerySession query,
        WorkspaceBinding incoming,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        var earlier = await query.Query<WorkspaceBinding>()
            .FirstOrDefaultAsync(b => b.OrgId == incoming.OrgId && b.WorkspaceKey == incoming.WorkspaceKey, ct);

        if (earlier is not null)
        {
            incoming.Id = earlier.Id;
            incoming.Version = earlier.Version;
            incoming.CreatedAt = earlier.CreatedAt;
            return MartenOps.Update(incoming);
        }

        if (incoming.Id == Guid.Empty)
            incoming.Id = Guid.NewGuid();

        return MartenOps.Insert(incoming);
    }

    /// <summary>
    /// Builds a delete <see cref="IMartenOp"/> for <c>(orgId, workspaceKey)</c>, or <c>null</c> if no binding exists.
    /// </summary>
    public static async Task<IMartenOp?> DeleteOpAsync(
        IQuerySession query,
        Guid orgId,
        string workspaceKey,
        CancellationToken ct)
    {
        var earlier = await query.Query<WorkspaceBinding>()
            .FirstOrDefaultAsync(b => b.OrgId == orgId && b.WorkspaceKey == workspaceKey, ct);

        return earlier is not null ? MartenOps.Delete<WorkspaceBinding>(earlier.Id) : null;
    }

    /// <summary>Deletes all workspace bindings referencing <paramref name="roomId"/> inside <paramref name="orgId"/>.</summary>
    public static void DeleteForRoom(IDocumentSession session, Guid orgId, Guid roomId) =>
        session.DeleteWhere<WorkspaceBinding>(b => b.OrgId == orgId && b.RoomId == roomId);

    /// <summary>Enqueues a batched query returning the subset of <paramref name="workspaceKeys"/> that have a persisted binding.</summary>
    public static Task<IReadOnlyList<string>> QueryBoundKeys(Marten.Services.BatchQuerying.IBatchedQuery batch, string[] workspaceKeys) =>
        batch.Query<WorkspaceBinding>()
            .Where(b => b.WorkspaceKey.IsOneOf(workspaceKeys))
            .Select(b => b.WorkspaceKey)
            .ToList();
}

/// <summary>Marten-backed <see cref="IWorkspaceBindingReader"/> delegating reads to <see cref="WorkspaceBindingStore"/>.</summary>
public sealed class StoreWorkspaceBindingReader(IDocumentStore store) : IWorkspaceBindingReader
{
    public async Task<WorkspaceBinding?> GetAsync(Guid orgId, string workspaceKey, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await new WorkspaceBindingStore(q).GetAsync(orgId, workspaceKey, ct);
    }
}
