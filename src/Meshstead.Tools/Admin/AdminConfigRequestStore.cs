using Marten;
using Meshstead.Config;

namespace Meshstead.Tools.Admin;

/// <summary>
/// Sole reader and writer of <see cref="AdminConfigRequest"/> documents in Marten.
/// Keeps all persistence and thread-erasure queries in one place (<c>ReadPathTests</c>).
/// </summary>
public sealed class AdminConfigRequestStore(IDocumentStore store)
{
    public Task<AdminConfigRequest?> FindByIdAsync(IQuerySession session, Guid id, CancellationToken ct) =>
        session.LoadAsync<AdminConfigRequest>(id, ct);

    public async Task<AdminConfigRequest?> FindByIdAsync(Guid id, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await q.LoadAsync<AdminConfigRequest>(id, ct);
    }

    public async Task<IReadOnlyList<AdminConfigRequest>> ListForThreadAsync(IQuerySession session, Guid threadId, CancellationToken ct)
    {
        var list = await session.Query<AdminConfigRequest>()
            .Where(r => r.ThreadId == threadId)
            .ToListAsync(ct);
        return [.. list.OrderBy(r => r.CreatedAt)];
    }

    public async Task<int> CountPendingForThreadAsync(Guid threadId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await q.Query<AdminConfigRequest>()
            .CountAsync(r => r.ThreadId == threadId && r.Status == AdminConfigRequestStatus.Pending, ct);
    }

    public static void StageInsert(IDocumentSession session, AdminConfigRequest request) => session.Insert(request);

    public static void StageUpdate(IDocumentSession session, AdminConfigRequest request) => session.Update(request);

    public static void EraseThread(IDocumentSession session, Guid threadId) =>
        session.DeleteWhere<AdminConfigRequest>(r => r.ThreadId == threadId);
}
