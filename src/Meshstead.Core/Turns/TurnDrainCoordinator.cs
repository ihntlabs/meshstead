namespace Meshstead.Turns;

/// <summary>Result of draining in-flight turn and tool steps during host shutdown.</summary>
public sealed record TurnDrainResult(int InitialActive, int RemainingActive, bool TimedOut, TimeSpan Elapsed);

/// <summary>
/// Coordinates graceful shutdown draining for in-flight turn and tool executions.
/// Once shutdown starts, newly arriving turn steps defer cleanly back to the durable queue while
/// already-active steps are awaited up to <see cref="DrainTimeout"/> before host teardown.
/// </summary>
public sealed class TurnDrainCoordinator
{
    public const int DefaultDrainTimeoutSeconds = 25;
    public const int MinDrainTimeoutSeconds = 1;
    public const int MaxDrainTimeoutSeconds = 300;

    /// <summary>Delay applied to newly arriving turn steps deferred during shutdown.</summary>
    public static readonly TimeSpan DeferDelay = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private bool _stopping;
    private int _activeCount;
    private TaskCompletionSource _drained = CompletedSignal();

    public TurnDrainCoordinator(TimeSpan? drainTimeout = null, TimeProvider? clock = null)
    {
        var timeout = drainTimeout ?? TimeSpan.FromSeconds(DefaultDrainTimeoutSeconds);
        DrainTimeout = ClampTimeout(timeout);
        _clock = clock ?? TimeProvider.System;
    }

    public TimeSpan DrainTimeout { get; }

    public bool IsStopping
    {
        get
        {
            lock (_gate) return _stopping;
        }
    }

    public int ActiveCount
    {
        get
        {
            lock (_gate) return _activeCount;
        }
    }

    public static TimeSpan ClampTimeout(TimeSpan timeout)
    {
        var seconds = Math.Clamp((int)Math.Ceiling(timeout.TotalSeconds), MinDrainTimeoutSeconds, MaxDrainTimeoutSeconds);
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>Marks shutdown as requested so new turn steps defer immediately.</summary>
    public void RequestStop()
    {
        lock (_gate) _stopping = true;
    }

    /// <summary>
    /// Attempts to enter a new turn step. Returns <c>false</c> once shutdown has started so the handler can
    /// defer the message back to the durable queue without starting a model call.
    /// </summary>
    public bool TryEnterStep(out IDisposable? lease)
    {
        lock (_gate)
        {
            if (_stopping)
            {
                lease = null;
                return false;
            }

            IncrementLocked();
            lease = new Lease(this);
            return true;
        }
    }

    /// <summary>
    /// Tracks an active step (such as a tool execution already dispatched by a running turn) so shutdown drain waits for it.
    /// </summary>
    public IDisposable EnterActive()
    {
        lock (_gate)
        {
            IncrementLocked();
            return new Lease(this);
        }
    }

    /// <summary>
    /// Stops admitting new turn steps and awaits completion of all currently active leases up to <see cref="DrainTimeout"/>.
    /// </summary>
    public async Task<TurnDrainResult> BeginDrainAsync(CancellationToken ct = default)
    {
        int initialActive;
        Task waitTask;
        lock (_gate)
        {
            _stopping = true;
            initialActive = _activeCount;
            waitTask = _activeCount == 0 ? Task.CompletedTask : _drained.Task;
        }

        if (initialActive == 0)
            return new TurnDrainResult(0, 0, TimedOut: false, TimeSpan.Zero);

        var started = _clock.GetTimestamp();
        var timedOut = false;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(DrainTimeout);
        try
        {
            await waitTask.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
        }

        var remaining = ActiveCount;
        if (remaining == 0) timedOut = false;

        return new TurnDrainResult(initialActive, remaining, timedOut, _clock.GetElapsedTime(started));
    }

    private void IncrementLocked()
    {
        _activeCount++;
        if (_activeCount == 1 && _drained.Task.IsCompleted)
            _drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void Exit()
    {
        lock (_gate)
        {
            if (_activeCount <= 0) return;
            _activeCount--;
            if (_activeCount == 0)
                _drained.TrySetResult();
        }
    }

    private static TaskCompletionSource CompletedSignal()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.TrySetResult();
        return tcs;
    }

    private sealed class Lease(TurnDrainCoordinator coordinator) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                coordinator.Exit();
        }
    }
}
