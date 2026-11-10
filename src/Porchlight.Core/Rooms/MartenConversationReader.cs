using Marten;
using Porchlight.Circles;

namespace Porchlight.Rooms;

public sealed class MartenConversationReader(IQuerySession session) : IConversationReader
{
    public const int MaxLast = 500;
    private const int PageSize = 200;

    public async Task<IReadOnlyList<MessageRecord>> ReadAsync(ThreadId thread, IReadOnlySet<PersonId> audience, CircleSnapshot circle, int last, CancellationToken ct)
    {
        if (last <= 0 || audience.Count == 0) return [];
        last = Math.Min(last, MaxLast);

        // Walk back from the newest message, keeping only what the whole audience may see,
        // until we have `last` of them or run out.
        var visible = new List<MessageRecord>(last);
        long? before = null;
        while (visible.Count < last)
        {
            var query = session.Query<MessageRecord>().Where(m => m.ThreadId == thread.Value);
            if (before is { } b) query = query.Where(m => m.Version < b);
            var page = await query.OrderByDescending(m => m.Version).Take(PageSize).ToListAsync(ct);
            if (page.Count == 0) break;

            foreach (var record in page)
            {
                if (VisibilityPolicy.UsableFor(audience, record.ToVisibility(), circle))
                {
                    visible.Add(record);
                    if (visible.Count == last) break;
                }
            }
            before = page[^1].Version;
            if (page.Count < PageSize) break;
        }

        visible.Reverse();
        return visible;
    }
}
