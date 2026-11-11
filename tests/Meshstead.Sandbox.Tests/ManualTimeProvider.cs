namespace Meshstead.Sandbox.Tests;

/// <summary>
/// A clock whose wall time stands still until the test moves it with <see cref="Advance"/>. Only the wall time is
/// manual: timers and timestamps are the system's, so a command's budget and an engine call's bound run in real time
/// and are not fired by a jump of five minutes. What reads <see cref="GetUtcNow"/> (a workspace's time of last use)
/// sees the jump.
/// </summary>
public sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private DateTimeOffset _now = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() { lock (_gate) return _now; }

    public void Advance(TimeSpan by) { lock (_gate) _now += by; }
}
