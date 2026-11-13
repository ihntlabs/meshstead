using System.Collections.Concurrent;
using Marten;
using Meshstead.Rooms;

namespace Meshstead.Web.Chat;

/// <summary>
/// A room's current people, remembered for <see cref="MaxAge"/> so a streamed reply's many deltas
/// check membership once, not once per token. Only deltas use it; every other send loads the room.
/// Removal stays prompt: the people endpoint's <c>RoomPeopleChanged</c> handler calls
/// <see cref="Evict"/>, and an entry is never older than <see cref="MaxAge"/> regardless.
/// A missing room is never cached.
/// </summary>
public sealed class RoomMembershipCache(Func<Guid, CancellationToken, Task<IReadOnlySet<Guid>?>> load, TimeProvider clock)
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(1);

    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<Guid, (IReadOnlySet<Guid> People, long At)> _entries = new();
    private long _evictions;

    /// <summary>The production loader: the room's people straight from the store.</summary>
    public static RoomMembershipCache For(IDocumentStore store, TimeProvider clock) => new(async (roomId, ct) =>
    {
        await using var q = store.QuerySession();
        // A room being deleted has no people: it is as gone here as it is to both gates.
        return await q.LoadAsync<Room>(roomId, ct) is { Gone: false } room ? room.People.ToHashSet() : null;
    }, clock);

    /// <summary>
    /// Age is measured with the clock's monotonic timestamp, never the wall clock: a host clock that
    /// steps backwards must not make an old entry look fresh.
    /// </summary>
    public async Task<IReadOnlySet<Guid>?> GetAsync(Guid roomId, CancellationToken ct)
    {
        var start = clock.GetTimestamp();
        if (_entries.TryGetValue(roomId, out var e) && clock.GetElapsedTime(e.At, start) < MaxAge) return e.People;

        long seen;
        lock (_gate) seen = _evictions;
        var people = await load(roomId, ct);
        // An eviction that landed while we were loading may have made this result stale: serve it, don't keep it.
        // Compare-then-store and Evict's increment-then-remove share one lock, so no eviction can slip between them.
        lock (_gate)
        {
            if (people is null || _evictions != seen) _entries.TryRemove(roomId, out _);
            else _entries[roomId] = (people, start);
        }
        return people;
    }

    public void Evict(Guid roomId)
    {
        lock (_gate)
        {
            _evictions++;
            _entries.TryRemove(roomId, out _);
        }
    }
}
