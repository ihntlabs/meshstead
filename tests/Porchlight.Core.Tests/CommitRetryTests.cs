using JasperFx;
using Marten.Exceptions;

namespace Porchlight.Turns;

public class CommitRetryTests
{
    private static readonly TimeSpan[] ThreeDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];

    private static StreamLockedException Locked() => new(Guid.NewGuid(), new InvalidOperationException("lock timeout"));

    /// <summary>A clock whose timers fire at once and remember how long they were asked to wait.</summary>
    private sealed class InstantClock : TimeProvider
    {
        public List<TimeSpan> Waits { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (Waits) Waits.Add(dueTime);
            _ = Task.Run(() => callback(state));
            return new NoTimer();
        }

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task retries_a_locked_commit_until_it_succeeds()
    {
        var calls = 0;
        var clock = new InstantClock();

        await CommitRetry.RunAsync(() =>
        {
            if (++calls <= 2) throw Locked();
            return Task.CompletedTask;
        }, ThreeDelays, clock, CancellationToken.None);

        calls.ShouldBe(3);
        clock.Waits.ShouldBe([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)]);
    }

    [Fact]
    public async Task retries_an_optimistic_concurrency_conflict_too()
    {
        var calls = 0;

        await CommitRetry.RunAsync(() =>
        {
            if (++calls == 1) throw new ConcurrencyException("conflict", typeof(object), Guid.NewGuid());
            return Task.CompletedTask;
        }, ThreeDelays, new InstantClock(), CancellationToken.None);

        calls.ShouldBe(2);
    }

    [Fact]
    public async Task gives_up_after_the_last_delay()
    {
        var calls = 0;
        var thrown = Locked();

        var e = await Should.ThrowAsync<StreamLockedException>(() => CommitRetry.RunAsync(() =>
        {
            calls++;
            throw thrown;
        }, ThreeDelays, new InstantClock(), CancellationToken.None));

        calls.ShouldBe(ThreeDelays.Length + 1);
        e.ShouldBeSameAs(thrown);
    }

    [Fact]
    public async Task does_not_retry_other_errors()
    {
        var calls = 0;

        await Should.ThrowAsync<InvalidOperationException>(() => CommitRetry.RunAsync(() =>
        {
            calls++;
            throw new InvalidOperationException("not a lock problem");
        }, ThreeDelays, new InstantClock(), CancellationToken.None));

        calls.ShouldBe(1);
    }
}
