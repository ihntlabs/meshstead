using System.Collections.Concurrent;
using Marten;
using Porchlight.Rooms;

namespace Porchlight.Web.Chat;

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

    private readonly ConcurrentDictionary<Guid, (IReadOnlySet<Guid> People, DateTimeOffset At)> _entries = new();
    private long _evictions;

    /// <summary>The production loader: the room's people straight from the store.</summary>
    public static RoomMembershipCache For(IDocumentStore store, TimeProvider clock) => new(async (roomId, ct) =>
    {
        await using var q = store.QuerySession();
        return await q.LoadAsync<Room>(roomId, ct) is { } room ? room.People.ToHashSet() : null;
    }, clock);

    public async Task<IReadOnlySet<Guid>?> GetAsync(Guid roomId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (_entries.TryGetValue(roomId, out var e) && now - e.At < MaxAge) return e.People;

        var seen = Interlocked.Read(ref _evictions);
        var people = await load(roomId, ct);
        // An eviction that landed while we were loading may have made this result stale: serve it, don't keep it.
        if (people is null || Interlocked.Read(ref _evictions) != seen) _entries.TryRemove(roomId, out _);
        else _entries[roomId] = (people, now);
        return people;
    }

    public void Evict(Guid roomId)
    {
        Interlocked.Increment(ref _evictions);
        _entries.TryRemove(roomId, out _);
    }
}
