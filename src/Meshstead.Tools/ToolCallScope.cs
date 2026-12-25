namespace Meshstead.Tools;

/// <summary>
/// The call a tool is running, as the message that asked for it says. Scoped: <see cref="ExecuteToolHandler"/> fills
/// it from the <c>ExecuteTool</c> as soon as it has opened the message's scope, and a tool reads it from the services
/// it is given. It is how a tool learns about its call without <see cref="ITool"/> changing.
/// </summary>
// Idiom deviation: a tool is not a Wolverine chain. One handler (ExecuteToolHandler) dispatches every ITool by hand, so
// Load-to-Handle values can't reach a tool, ToolCall is a wire record, and changing ITool for one tool's need would touch every
// tool. The call's facts (Approved among them) travel in this mutable scoped object instead, and a tool resolves it with
// GetRequiredService from the IServiceProvider that ITool's own contract hands it (the message's scope), as WebFetchTool already
// reads ApprovedKey and SeenUrls. The owner kept this runtime in the idiom cleanup (K2, K11).
public sealed class ToolCallScope
{
    public Guid TurnId;
    public int Step;
    public string CallId = "";
    /// <summary>How long this call may run: the shorter of the tool's timeout and the call's stored budget.</summary>
    public TimeSpan Budget;
    /// <summary>
    /// Whether a person approved this call on its card (<c>ExecuteTool.Approved</c>). Set only once the handler has found the same
    /// need again, just before the tool runs; a tool's <c>ApprovalNeededAsync</c> never sees it set.
    /// </summary>
    public bool Approved;
    /// <summary>The key the call was approved under (Task 18).</summary>
    public string? ApprovedKey;
    /// <summary>
    /// The most characters this call's result may have before it is cut (the handler's answer to <c>ToolSettings.MaxResultChars</c> and
    /// <c>ExecuteTool.MaxResultChars</c>); 0 until the handler sets it. A tool that pages (<c>artifact_read</c>) keeps a page inside it.
    /// </summary>
    public int MaxResultChars;
    /// <summary>Current subagent delegation depth (0 for a root conversation turn).</summary>
    public int DelegationDepth;
    /// <summary>When executing inside an isolated subagent run, that run's id; null for a root turn.</summary>
    public Guid? ParentSubagentRunId;
    /// <summary>When executing inside a subagent run, the intersected toolset offered to that subagent.</summary>
    public IReadOnlyCollection<string>? EffectiveTools;
    /// <summary>True when executing inside a Code Mode broker call (disables interactive prompts and MCP UI artifact writes).</summary>
    public bool IsCodeMode;
    /// <summary>Set by <c>delegate_task</c> when it spawns a child run during a subagent step.</summary>
    public Guid? LastSpawnedSubagentRunId;
    /// <summary>
    /// The call's turn, as the handler rebuilt it from the message: whose connection a tool reaches (<c>ConnectionAccess</c>) is read from
    /// here, never from anything the tool says. Null until the handler sets it, and then no connection is reached. Set once: the
    /// handler opens a scope for each message, so a second set is never the call's own.
    /// </summary>
    public TurnContext? Context
    {
        get => _context;
        set => _context = _context is null ? value : throw new InvalidOperationException("A tool call's turn is set once, by the handler.");
    }
    private TurnContext? _context;

    private PauseableBudget? _pauseableBudget;

    internal void AttachBudget(PauseableBudget budget) => _pauseableBudget = budget;

    /// <summary>Remaining active budget (if attached); falls back to <see cref="Budget"/>.</summary>
    public TimeSpan RemainingBudget => _pauseableBudget?.Remaining ?? Budget;

    /// <summary>Total time this call's budget has been suspended while awaiting interactive user input.</summary>
    public TimeSpan TotalSuspended => _pauseableBudget?.TotalSuspended ?? TimeSpan.Zero;

    /// <summary>
    /// Suspends the tool call's timeout budget while awaiting interactive user input (such as MCP elicitation).
    /// Returns false if the timeout has already fired (never revives an expired budget).
    /// </summary>
    public bool TrySuspendBudget(out IDisposable? resumeHandle)
    {
        if (_pauseableBudget is null)
        {
            resumeHandle = NoopDisposable.Instance;
            return true;
        }
        return _pauseableBudget.TrySuspend(out resumeHandle);
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }
}

/// <summary>
/// Thread-safe pauseable budget backed by a <see cref="CancellationTokenSource"/> and <see cref="TimeProvider"/>.
/// </summary>
internal sealed class PauseableBudget
{
    private readonly CancellationTokenSource _cts;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private DateTimeOffset _activeSince;
    private TimeSpan _remaining;
    private TimeSpan _totalSuspended;
    private int _suspendDepth;

    public PauseableBudget(CancellationTokenSource cts, TimeSpan initialBudget, TimeProvider clock)
    {
        _cts = cts;
        _clock = clock;
        _remaining = initialBudget > TimeSpan.Zero ? initialBudget : TimeSpan.Zero;
        _activeSince = clock.GetUtcNow();
    }

    public TimeSpan Remaining
    {
        get
        {
            lock (_gate)
            {
                if (_suspendDepth > 0) return _remaining;
                var elapsed = _clock.GetUtcNow() - _activeSince;
                var rem = _remaining - (elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero);
                return rem > TimeSpan.Zero ? rem : TimeSpan.Zero;
            }
        }
    }

    public TimeSpan TotalSuspended
    {
        get
        {
            lock (_gate)
            {
                return _totalSuspended;
            }
        }
    }

    public bool TrySuspend(out IDisposable? resumeHandle)
    {
        lock (_gate)
        {
            if (_cts.IsCancellationRequested)
            {
                resumeHandle = null;
                return false;
            }

            var now = _clock.GetUtcNow();
            if (_suspendDepth == 0)
            {
                var elapsed = now - _activeSince;
                if (elapsed > TimeSpan.Zero)
                    _remaining = _remaining > elapsed ? _remaining - elapsed : TimeSpan.Zero;

                if (_remaining <= TimeSpan.Zero)
                {
                    resumeHandle = null;
                    return false;
                }

                try
                {
                    _cts.CancelAfter(Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException)
                {
                    resumeHandle = null;
                    return false;
                }
            }

            _suspendDepth++;
            resumeHandle = new ResumeHandle(this, now);
            return true;
        }
    }

    private void Resume(DateTimeOffset pausedAt)
    {
        lock (_gate)
        {
            if (_suspendDepth <= 0) return;
            _suspendDepth--;
            if (_suspendDepth > 0) return;

            var now = _clock.GetUtcNow();
            var pausedFor = now - pausedAt;
            if (pausedFor > TimeSpan.Zero)
                _totalSuspended += pausedFor;

            _activeSince = now;
            if (_cts.IsCancellationRequested) return;

            try
            {
                _cts.CancelAfter(_remaining > TimeSpan.Zero ? _remaining : TimeSpan.FromMilliseconds(1));
            }
            catch (ObjectDisposedException)
            {
                // Call already finished/disposed.
            }
        }
    }

    private sealed class ResumeHandle(PauseableBudget owner, DateTimeOffset pausedAt) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Resume(pausedAt);
        }
    }
}
