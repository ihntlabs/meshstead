using Meshstead.Messages;
using Meshstead.Providers;
using Meshstead.Rooms;

namespace Meshstead.Turns;

/// <summary>
/// Start one agent's turn in response to a person's message: claim the thread, then hand over to
/// <see cref="DecideNext"/>. Processed in the thread's queue partition.
/// <see cref="NamedPlainly"/>: the agent was named without <c>@</c>, so it may be talked about.
/// It has no message alias on purpose: renaming it would strand messages already queued under its type name.
/// </summary>
public sealed record RunTurn(Guid ThreadId, Guid TriggerMessageId, string Agent, TurnMode Mode = TurnMode.Required, bool NamedPlainly = false) : IThreadMessage;

/// <summary>Turn limits. A singleton so tests can shorten the timeout, the commit delays and the retries.</summary>
public sealed class TurnSettings
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);

    public TimeSpan Timeout { get; set; } = DefaultTimeout;

    /// <summary>Waits between attempts to commit a finished reply that lost a lock race. Tests shorten them.</summary>
    public IReadOnlyList<TimeSpan> CommitDelays { get; set; } = CommitRetry.ProductionDelays;

    /// <summary>
    /// Waits before each retry of a model call that failed transiently; one entry per retry. The longest,
    /// plus one call, must fit inside the lease, which a retry renews.
    /// </summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; set; } = ErrorDecisions.ProductionRetryDelays;

    /// <summary>The most steps (model decisions) one turn may take.</summary>
    public int MaxSteps { get; set; } = 12;

    /// <summary>How long after a decision its tool calls may still start. Past it, a call that changes anything is not run.</summary>
    public static readonly TimeSpan DefaultToolStartWindow = TimeSpan.FromSeconds(60);

    /// <summary>The tools queue's execution limit: the longest one tool call's handler may run.</summary>
    public static readonly TimeSpan ToolExecutionLimit = TimeSpan.FromSeconds(90);

    /// <summary>
    /// How long a step's tool calls have to start, from the decision that asked for them. It plus
    /// <see cref="ToolExecutionLimit"/> must stay inside the lease, so no call can start after its turn could have
    /// been closed as interrupted (<see cref="LeaseProblem"/>; the host checks it at startup). Tests shorten it.
    /// </summary>
    public TimeSpan ToolStartWindow { get; set; } = DefaultToolStartWindow;

    /// <summary>How long an approval may wait for a person by default: a day.</summary>
    public static readonly TimeSpan DefaultApprovalLifetime = TimeSpan.FromHours(24);

    /// <summary>
    /// How long a tool call may wait for a person's approval before it lapses and is declined
    /// (<c>Meshstead:Approvals:ExpireHours</c>). Tests change it.
    /// </summary>
    public TimeSpan ApprovalLifetime { get; set; } = DefaultApprovalLifetime;

    /// <summary>
    /// How long a turn's lease must last: the turn's timeout plus a minute of headroom. It runs from the
    /// turn's last activity (<see cref="Meshstead.Rooms.TurnRecord.LastActivityAt"/>), not from its start.
    /// </summary>
    public static TimeSpan Lease(TimeSpan timeout) => timeout + TimeSpan.FromSeconds(60);

    /// <summary>
    /// Why these limits cannot hold the lease invariant (a tool call that starts as late as
    /// <see cref="ToolStartWindow"/> allows, and runs for <see cref="ToolExecutionLimit"/>, ends inside
    /// <see cref="Lease"/>), or that <see cref="MaxSteps"/> is below 1; null when neither.
    /// </summary>
    public string? LeaseProblem()
    {
        if (MaxSteps < 1) return $"MaxSteps is {MaxSteps}; it must be at least 1.";
        if (ToolStartWindow + ToolExecutionLimit < Lease(Timeout)) return null;
        var least = (int)Math.Floor((ToolStartWindow + ToolExecutionLimit - Lease(TimeSpan.Zero)).TotalSeconds) + 1;
        return $"the timeout is {Timeout.TotalSeconds:0} s; it must be at least {least} s. A tool call may start up to "
            + $"{ToolStartWindow.TotalSeconds:0} s after the step that asked for it and run for up to {ToolExecutionLimit.TotalSeconds:0} s, "
            + "and it must end inside the turn's lease (the timeout plus 60 s), or it could still be running after its turn was closed as interrupted.";
    }
}
