using Marten;

namespace Meshstead.Vault;

/// <summary>
/// Sole reader and writer of <see cref="VaultRequest"/> documents in Marten.
/// Keeps all persistence and thread-erasure queries in one place (<c>ReadPathTests</c>).
/// </summary>
public sealed class VaultRequestStore(IDocumentStore store)
{
    public Task<VaultRequest?> FindByIdAsync(IQuerySession session, Guid id, CancellationToken ct) =>
        session.LoadAsync<VaultRequest>(id, ct);

    public async Task<VaultRequest?> FindByIdAsync(Guid id, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await q.LoadAsync<VaultRequest>(id, ct);
    }

    public async Task<IReadOnlyList<VaultRequest>> ListForThreadAsync(IQuerySession session, Guid threadId, CancellationToken ct)
    {
        var list = await session.Query<VaultRequest>()
            .Where(v => v.ThreadId == threadId)
            .ToListAsync(ct);
        return [.. list.OrderBy(v => v.CreatedAt)];
    }

    public async Task<IReadOnlyList<VaultRequest>> ListForThreadAsync(Guid threadId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await ListForThreadAsync(q, threadId, ct);
    }

    public async Task<int> CountPendingForThreadAsync(Guid threadId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await q.Query<VaultRequest>()
            .CountAsync(v => v.ThreadId == threadId && v.Status == VaultRequestStatus.Pending, ct);
    }

    /// <summary>Finds a submitted <see cref="VaultRequest"/> in the thread by request ID or by <see cref="VaultRequest.SecretName"/>.</summary>
    public async Task<VaultRequest?> FindSubmittedAsync(Guid orgId, Guid roomId, Guid threadId, Guid targetPersonId, string vaultRef, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(vaultRef)) return null;
        var trimmed = vaultRef.Trim();
        await using var q = store.QuerySession();

        if (Guid.TryParse(trimmed, out var id))
        {
            var found = await q.LoadAsync<VaultRequest>(id, ct);
            return found is not null
                && found.OrgId == orgId
                && found.RoomId == roomId
                && found.ThreadId == threadId
                && found.TargetPersonId == targetPersonId
                && found.Status == VaultRequestStatus.Submitted
                ? found
                : null;
        }

        var normalizedSecret = trimmed.ToUpperInvariant();
        var matches = await q.Query<VaultRequest>()
            .Where(v => v.ThreadId == threadId
                && v.OrgId == orgId
                && v.RoomId == roomId
                && v.TargetPersonId == targetPersonId
                && v.SecretName == normalizedSecret
                && v.Status == VaultRequestStatus.Submitted)
            .ToListAsync(ct);

        return matches
            .OrderByDescending(v => v.SubmittedAt ?? v.CreatedAt)
            .FirstOrDefault();
    }

    public static void StageInsert(IDocumentSession session, VaultRequest request) => session.Insert(request);

    public static void StageUpdate(IDocumentSession session, VaultRequest request) => session.Update(request);

    public static void EraseThread(IDocumentSession session, Guid threadId) =>
        session.DeleteWhere<VaultRequest>(v => v.ThreadId == threadId);
}
