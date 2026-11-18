namespace Meshstead.Tools;

/// <summary>
/// The core's attempt cap: a token bucket per workspace key, <paramref name="perSecond"/> attempts a second with a burst of
/// <paramref name="burst"/>, taken before anything is looked up or read. The sandbox service holds its own copy with the same figures.
/// A scratch run's key is new for every run, so the table is swept at most once a minute: a bucket that has refilled to its burst is
/// the same as no bucket, and is dropped.
/// </summary>
public sealed class AttemptCap(int perSecond, int burst, TimeProvider time)
{
    private static readonly TimeSpan SweepEvery = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);
    private DateTimeOffset? _swept;

    /// <summary>How many keys have a bucket now: those not refilled to their burst at the last sweep, and those used since.</summary>
    internal int Keys
    {
        get { lock (_buckets) return _buckets.Count; }
    }

    /// <summary>True, taking one attempt, when <paramref name="key"/> has one left; false when it is over the rate.</summary>
    public bool TryTake(string key)
    {
        var now = time.GetUtcNow();
        lock (_buckets)
        {
            SweepLocked(now);
            if (!_buckets.TryGetValue(key, out var bucket))
                _buckets[key] = bucket = new Bucket(burst, now);
            bucket.Tokens = TokensAt(bucket, now);
            bucket.At = now;
            if (bucket.Tokens < 1) return false;
            bucket.Tokens -= 1;
            return true;
        }
    }

    // A clock set back refills nothing.
    private double TokensAt(Bucket bucket, DateTimeOffset now) =>
        Math.Min(burst, bucket.Tokens + Math.Max(0, (now - bucket.At).TotalSeconds) * perSecond);

    private void SweepLocked(DateTimeOffset now)
    {
        if (_swept is { } at && now - at < SweepEvery) return;
        _swept = now;
        foreach (var (key, bucket) in _buckets.ToList())
            if (TokensAt(bucket, now) >= burst) _buckets.Remove(key);
    }

    private sealed class Bucket(double tokens, DateTimeOffset at)
    {
        public double Tokens { get; set; } = tokens;
        public DateTimeOffset At { get; set; } = at;
    }
}
