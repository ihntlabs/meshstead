namespace Meshstead.Tools;

/// <summary>
/// The core's attempt cap: a token bucket per workspace key, <paramref name="perSecond"/> attempts a second with a burst of
/// <paramref name="burst"/>, taken before anything is looked up or read. The sandbox service holds its own copy with the same figures.
/// Keys are only those the sandbox service framed with the egress token, so the table grows only with real workspaces.
/// </summary>
public sealed class AttemptCap(int perSecond, int burst, TimeProvider time)
{
    private readonly Dictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);

    /// <summary>True, taking one attempt, when <paramref name="key"/> has one left; false when it is over the rate.</summary>
    public bool TryTake(string key)
    {
        var now = time.GetUtcNow();
        lock (_buckets)
        {
            if (!_buckets.TryGetValue(key, out var bucket))
                _buckets[key] = bucket = new Bucket(burst, now);
            // A clock set back refills nothing.
            var refill = Math.Max(0, (now - bucket.At).TotalSeconds) * perSecond;
            bucket.Tokens = Math.Min(burst, bucket.Tokens + refill);
            bucket.At = now;
            if (bucket.Tokens < 1) return false;
            bucket.Tokens -= 1;
            return true;
        }
    }

    private sealed class Bucket(double tokens, DateTimeOffset at)
    {
        public double Tokens { get; set; } = tokens;
        public DateTimeOffset At { get; set; } = at;
    }
}
