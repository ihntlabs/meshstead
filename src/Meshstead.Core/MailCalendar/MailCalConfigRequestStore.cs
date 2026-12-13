using Marten;

namespace Meshstead.MailCalendar;

/// <summary>
/// Sole reader and writer of <see cref="MailCalConfigRequest"/> documents in Marten.
/// Keeps all persistence and thread-erasure queries in one place (<c>ReadPathTests</c>).
/// </summary>
public sealed class MailCalConfigRequestStore(IDocumentStore store)
{
    public Task<MailCalConfigRequest?> FindByIdAsync(IQuerySession session, Guid id, CancellationToken ct) =>
        session.LoadAsync<MailCalConfigRequest>(id, ct);

    public async Task<MailCalConfigRequest?> FindByIdAsync(Guid id, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await q.LoadAsync<MailCalConfigRequest>(id, ct);
    }

    public async Task<IReadOnlyList<MailCalConfigRequest>> ListForThreadAsync(IQuerySession session, Guid threadId, CancellationToken ct)
    {
        var list = await session.Query<MailCalConfigRequest>()
            .Where(r => r.ThreadId == threadId)
            .ToListAsync(ct);
        return [.. list.OrderBy(r => r.CreatedAt)];
    }

    public async Task<int> CountPendingForThreadAsync(Guid threadId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await q.Query<MailCalConfigRequest>()
            .CountAsync(r => r.ThreadId == threadId && r.Status == MailCalConfigRequestStatus.Pending, ct);
    }

    public static void StageInsert(IDocumentSession session, MailCalConfigRequest request) => session.Insert(request);

    public static void StageUpdate(IDocumentSession session, MailCalConfigRequest request) => session.Update(request);

    public static void EraseThread(IDocumentSession session, Guid threadId) =>
        session.DeleteWhere<MailCalConfigRequest>(r => r.ThreadId == threadId);
}
