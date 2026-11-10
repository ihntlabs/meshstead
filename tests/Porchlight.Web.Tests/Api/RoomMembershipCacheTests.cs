using Porchlight.Web.Chat;

namespace Porchlight.Web.Tests.Api;

public sealed class RoomMembershipCacheTests
{
    /// <summary>A clock that only moves when told to.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 10, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class CountingLoader(IReadOnlySet<Guid>? result)
    {
        public int Loads;
        public Task<IReadOnlySet<Guid>?> LoadAsync(Guid room, CancellationToken ct)
        {
            Interlocked.Increment(ref Loads);
            return Task.FromResult(result);
        }
    }

    private static (RoomMembershipCache Cache, CountingLoader Loader, ManualClock Clock) Make(IReadOnlySet<Guid>? result)
    {
        var loader = new CountingLoader(result);
        var clock = new ManualClock();
        return (new RoomMembershipCache(loader.LoadAsync, clock), loader, clock);
    }

    private static readonly Guid Room = Guid.NewGuid();
    private static IReadOnlySet<Guid> People => new HashSet<Guid> { Guid.NewGuid() };

    [Fact]
    public async Task many_gets_within_a_second_load_once()
    {
        var (cache, loader, clock) = Make(People);
        for (var i = 0; i < 100; i++)
        {
            (await cache.GetAsync(Room, CancellationToken.None)).ShouldNotBeNull();
            clock.Advance(TimeSpan.FromMilliseconds(5));
        }
        loader.Loads.ShouldBe(1);
    }

    [Fact]
    public async Task an_entry_older_than_a_second_reloads()
    {
        var (cache, loader, clock) = Make(People);
        await cache.GetAsync(Room, CancellationToken.None);
        clock.Advance(RoomMembershipCache.MaxAge + TimeSpan.FromMilliseconds(1));
        await cache.GetAsync(Room, CancellationToken.None);
        loader.Loads.ShouldBe(2);
    }

    [Fact]
    public async Task evict_forces_a_reload()
    {
        var (cache, loader, _) = Make(People);
        await cache.GetAsync(Room, CancellationToken.None);
        cache.Evict(Room);
        await cache.GetAsync(Room, CancellationToken.None);
        loader.Loads.ShouldBe(2);
    }

    [Fact]
    public async Task a_missing_room_is_not_cached()
    {
        var (cache, loader, _) = Make(null);
        (await cache.GetAsync(Room, CancellationToken.None)).ShouldBeNull();
        (await cache.GetAsync(Room, CancellationToken.None)).ShouldBeNull();
        loader.Loads.ShouldBe(2);
    }
}
