namespace Meshstead.Web.Tests;

/// <summary>
/// Test-only clock: the system's time plus an offset the test moves forward (<see cref="Advance"/>), so a test can be
/// "200 s after the decision" without waiting. The host resolves it as its <see cref="TimeProvider"/>; with no offset it
/// is the system clock, so every other test sees real time.
/// <para>
/// Timers: by default they are the system's, in real time, unmoved by <see cref="Advance"/>: a tool's own timeout inside
/// the host does not fire because the test jumped the clock. A clock made with <c>jumpTimers: true</c> fires every
/// timer whose due time the jump passes, as a direct call to a handler with its own clock needs: inside <see cref="Advance"/>, on
/// the caller's thread, so that when it returns the callbacks of the timers it passed have run (a cancellation token they
/// cancel is cancelled), and a test reads their effect then without waiting for it.
/// </para>
/// </summary>
public sealed class TestClock(bool jumpTimers = false) : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<JumpTimer> _timers = [];
    private TimeSpan _offset;

    public override DateTimeOffset GetUtcNow() { lock (_lock) return System.GetUtcNow() + _offset; }

    public void Advance(TimeSpan by)
    {
        List<JumpTimer> timers;
        lock (_lock)
        {
            _offset += by;
            timers = [.. _timers];
        }
        foreach (var t in timers) t.Reschedule(fireDueNow: true);
    }

    public void Reset() { lock (_lock) _offset = TimeSpan.Zero; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (!jumpTimers) return System.CreateTimer(callback, state, dueTime, period);
        if (period != Timeout.InfiniteTimeSpan && period != TimeSpan.Zero)
            throw new NotSupportedException("A jumping TestClock supports one-shot timers only.");
        var timer = new JumpTimer(this, callback, state);
        lock (_lock) _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>A one-shot timer due at a time on this clock: a system timer for what is left, set again on every jump.</summary>
    private sealed class JumpTimer : ITimer
    {
        private readonly TestClock _clock;
        private readonly ITimer _inner;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private readonly Lock _lock = new();
        private DateTimeOffset? _due;

        public JumpTimer(TestClock clock, TimerCallback callback, object? state)
        {
            _clock = clock;
            _callback = callback;
            _state = state;
            _inner = System.CreateTimer(_ =>
            {
                lock (_lock)
                {
                    if (_due is null) return;
                    _due = null;
                }
                callback(state);
            }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_lock) _due = dueTime == Timeout.InfiniteTimeSpan ? null : _clock.GetUtcNow() + dueTime;
            Reschedule();
            return true;
        }

        /// <summary>
        /// Sets the system timer for what is left. With <paramref name="fireDueNow"/> (a jump), a timer already due is not left
        /// to the system timer, which would fire it on another thread some time later: its callback runs here, once.
        /// </summary>
        public void Reschedule(bool fireDueNow = false)
        {
            lock (_lock)
            {
                if (_due is not { } due) return;
                var left = due - _clock.GetUtcNow();
                if (left > TimeSpan.Zero || !fireDueNow)
                {
                    _inner.Change(left < TimeSpan.Zero ? TimeSpan.Zero : left, Timeout.InfiniteTimeSpan);
                    return;
                }
                _due = null;
                _inner.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            _callback(_state);
        }

        public void Dispose()
        {
            lock (_lock) _due = null;
            lock (_clock._lock) _clock._timers.Remove(this);
            _inner.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
