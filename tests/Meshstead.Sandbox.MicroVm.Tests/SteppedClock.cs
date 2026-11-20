namespace Meshstead.Sandbox.MicroVm.Tests;

// A copy of Meshstead.Sandbox.Tests' SteppedClock (in ExecDecisionTests.cs there, which this project does not compile): the exec rows
// here are those rows' template, on the microVM backend.

/// <summary>
/// A clock that stands still until a test moves it (<see cref="Advance"/>): its timestamps, its wall time and every timer made from it
/// (a token's <c>CancelAfter</c>, a <c>Task.Delay</c> or <c>WaitAsync</c> on it) move only then, each timer firing once its time has come.
/// </summary>
internal sealed class SteppedClock : TimeProvider
{
    private static readonly DateTimeOffset Epoch = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
    private readonly Lock _gate = new();
    private readonly List<Stepped> _timers = [];
    private long _now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (_gate) return _now;
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate) return Epoch + TimeSpan.FromTicks(_now);
    }

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Stepped(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves the clock on, then fires each timer that is due, in the order they fall due (outside the clock's lock).</summary>
    public void Advance(TimeSpan by)
    {
        lock (_gate) _now += by.Ticks;
        while (true)
        {
            Stepped? due;
            lock (_gate) due = _timers.Where(t => t.Due <= _now).OrderBy(t => t.Due).FirstOrDefault();
            if (due is null) return;
            due.Fire();
        }
    }

    private sealed class Stepped(SteppedClock clock, TimerCallback callback, object? state) : ITimer
    {
        private long _period;

        public long Due { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                clock._timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan) return true;
                Due = clock._now + dueTime.Ticks;
                _period = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks;
                clock._timers.Add(this);
            }
            return true;
        }

        public void Fire()
        {
            lock (clock._gate)
            {
                clock._timers.Remove(this);
                if (_period > 0)
                {
                    Due += _period;
                    clock._timers.Add(this);
                }
            }
            callback(state);
        }

        public void Dispose()
        {
            lock (clock._gate) clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
