using Porchlight.Web.Chat;

namespace Porchlight.Web.Tests.Api;

public sealed class RoomMembershipCacheTests
{
    /// <summary>
    /// A clock that only moves when told to. Timestamps (milliseconds) and the wall clock move
    /// independently, so a test can step the wall clock back while monotonic time advances.
    /// </summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        private DateTimeOffset _now = new(2026, 11, 10, 12, 0, 0, TimeSpan.Zero);
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) { _ticks += (long)by.TotalMilliseconds; _now += by; }
        public void StepWallClockBack(TimeSpan by) => _now -= by;
    }

    private sealed class CountingLoader(IReadOnlySet<Guid>? result)
    {
        public int Loads;
        /// <summary>Runs in the middle of a load, e.g. an eviction that lands while the room is being read.</summary>
        public Action<Guid>? DuringLoad;
        public Task<IReadOnlySet<Guid>?> LoadAsync(Guid room, CancellationToken ct)
        {
            Interlocked.Increment(ref Loads);
            DuringLoad?.Invoke(room);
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

    [Fact]
    public async Task an_eviction_during_a_load_stops_that_result_being_cached()
    {
        var (cache, loader, _) = Make(People);
        loader.DuringLoad = room => { loader.DuringLoad = null; cache.Evict(room); };

        (await cache.GetAsync(Room, CancellationToken.None)).ShouldNotBeNull(); // served, but pre-eviction
        await cache.GetAsync(Room, CancellationToken.None);

        loader.Loads.ShouldBe(2);
    }

    [Fact]
    public async Task a_wall_clock_stepping_back_does_not_keep_an_entry_fresh()
    {
        var (cache, loader, clock) = Make(People);
        await cache.GetAsync(Room, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(5));
        clock.StepWallClockBack(TimeSpan.FromMinutes(10)); // wall time now earlier than when the entry was stored
        await cache.GetAsync(Room, CancellationToken.None);
        loader.Loads.ShouldBe(2);
    }
}
