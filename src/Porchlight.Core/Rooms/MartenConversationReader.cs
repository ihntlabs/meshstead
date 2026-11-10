using Marten;
using Porchlight.Circles;

namespace Porchlight.Rooms;

/// <summary>
/// The one read path for message history (guarded by LayoutTests.single_read_path_for_message_records).
/// SQL narrows the candidates; <see cref="VisibilityPolicy.UsableFor"/> decides every returned row.
/// </summary>
public sealed class MartenConversationReader(IQuerySession session) : IConversationReader
{
    public const int MaxLast = 500;
    private const int PageSize = 200;

    public async Task<IReadOnlyList<MessageRecord>> ReadAsync(ThreadId thread, IReadOnlySet<PersonId> audience, CircleSnapshot circle, int last, CancellationToken ct)
    {
        if (last <= 0 || audience.Count == 0) return [];
        last = Math.Min(last, MaxLast);

        var scopes = CandidateScopes(audience, circle);

        // Walk back from the newest candidate, keeping only what the whole audience may see, until
        // we have `last` of them or run out. Candidates the policy rejects (shares to someone else,
        // tag rules, guests) are why this can still take more than one page.
        var visible = new List<MessageRecord>(last);
        long? before = null;
        while (visible.Count < last)
        {
            var query = session.Query<MessageRecord>()
                .Where(m => m.ThreadId == thread.Value && (m.Scope.IsOneOf(scopes) || m.SharedWith.Any()));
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

    /// <summary>
    /// A superset of the unshared scopes <see cref="VisibilityPolicy.UsableFor"/> can accept for this
    /// audience: the circle, every room the whole audience is in, and the person when the audience is
    /// one person. Any shared record is also a candidate. Tags, roles and the guest flag only narrow,
    /// so they are left to the policy. Matching is on the canonical spelling, which the projection stores.
    /// </summary>
    private static string[] CandidateScopes(IReadOnlySet<PersonId> audience, CircleSnapshot circle)
    {
        var scopes = new List<string> { Scope.Circle(circle.Id).ToString() };
        foreach (var (room, members) in circle.RoomMembers)
            if (audience.All(members.Contains))
                scopes.Add(Scope.Room(room).ToString());
        if (audience.Count == 1)
            scopes.Add(Scope.Person(audience.First()).ToString());
        return [.. scopes];
    }
}
