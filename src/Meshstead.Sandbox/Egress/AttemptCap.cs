namespace Meshstead.Sandbox;

/// <summary>
/// One workspace's attempt cap in the sandbox service: a token bucket of <see cref="PerSecond"/> attempts a second with a burst of
/// <see cref="Burst"/>, the core's figures (the core holds its own). It is taken when a connection is accepted, before any byte of it is read,
/// so it bounds what one workspace can keep this service busy with. The bucket lives with the workspace's socket and goes with it, so there is
/// no table to sweep. (A second copy: the sandbox does not reference the core's tools module.)
/// </summary>
internal sealed class AttemptCap(TimeProvider time)
{
    public const int PerSecond = 20;
    public const int Burst = 100;

    private readonly Lock _gate = new();
    private double _tokens = Burst;
    private DateTimeOffset _at = time.GetUtcNow();

    /// <summary>How long until one attempt is left: zero when one is.</summary>
    public TimeSpan NextIn()
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            var tokens = Math.Min(Burst, _tokens + Math.Max(0, (now - _at).TotalSeconds) * PerSecond);
            return tokens >= 1 ? TimeSpan.Zero : TimeSpan.FromSeconds((1 - tokens) / PerSecond);
        }
    }

    /// <summary>True, taking one attempt, when one is left; false when the workspace is over the rate.</summary>
    public bool TryTake()
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            // A clock set back refills nothing.
            _tokens = Math.Min(Burst, _tokens + Math.Max(0, (now - _at).TotalSeconds) * PerSecond);
            _at = now;
            if (_tokens < 1) return false;
            _tokens -= 1;
            return true;
        }
    }
}
