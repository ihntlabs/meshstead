using Meshstead.Agents;
using Meshstead.Messages;
using Meshstead.Providers;
using Meshstead.Rooms;
using Wolverine.Attributes;

namespace Meshstead.Turns;

/// <summary>
/// Start one agent's turn in response to a person's message: claim the thread, then hand over to
/// <see cref="DecideNext"/>. Processed in the thread's queue partition.
/// <see cref="NamedPlainly"/>: the agent was named without <c>@</c>, so it may be talked about.
/// Its message name is pinned to what it has always been, the type's full name: <c>RunTurn</c> is queued, scheduled and
/// delayed under it, so any other name would strand the messages already stored. That is why it is not versioned like its
/// siblings (<c>meshstead.turn.decide.v1</c>). Pinned on the type, so renaming or moving the type cannot change it.
/// </summary>
[MessageIdentity("Meshstead.Turns.RunTurn")]
public sealed record RunTurn(Guid ThreadId, Guid TriggerMessageId, string Agent, TurnMode Mode = TurnMode.Required, bool NamedPlainly = false, bool WaitForAgentIdle = false, Guid? TurnId = null, ReasoningEffort? ReasoningEffort = null, bool ForceEscalate = false) : IThreadMessage;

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

    /// <summary>
    /// The most steps (model decisions) one turn may take (<c>Meshstead:Turns:MaxSteps</c>). Raised from 60 to 250
    /// so long coding and research tasks are not silently truncated; also bounded by wall-clock time and token budget.
    /// </summary>
    public int MaxSteps { get; set; } = DefaultMaxSteps;

    public const int DefaultMaxSteps = 250;

    /// <summary>Default wall-clock duration guard per turn: 30 minutes (<c>TimeSpan.Zero</c> disables).</summary>
    public static readonly TimeSpan DefaultMaxTurnDuration = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Maximum wall-clock duration one turn may run from <c>StartedAt</c> (<c>Meshstead:Turns:MaxDurationSeconds</c>).
    /// <see cref="TimeSpan.Zero"/> disables the wall-clock guard.
    /// </summary>
    public TimeSpan MaxTurnDuration { get; set; } = DefaultMaxTurnDuration;

    /// <summary>Default cumulative token budget per turn (input + output tokens): 5,000,000 (<c>0</c> disables).</summary>
    public const long DefaultMaxTurnTokens = 5_000_000;

    /// <summary>
    /// Maximum cumulative input + output tokens one turn may spend (<c>Meshstead:Turns:MaxTokens</c>).
    /// <c>0</c> disables the token-budget guard.
    /// </summary>
    public long MaxTurnTokens { get; set; } = DefaultMaxTurnTokens;

    /// <summary>Default consecutive identical/failing steps before injecting a doom-loop nudge (<c>0</c> disables).</summary>
    public const int DefaultDoomLoopNudgeThreshold = 3;

    /// <summary>Default consecutive identical/failing steps before tripping the doom-loop circuit breaker (<c>0</c> disables).</summary>
    public const int DefaultDoomLoopBreakThreshold = 5;

    /// <summary>Consecutive identical or failing steps before injecting a doom-loop nudge (<c>0</c> disables).</summary>
    public int DoomLoopNudgeThreshold { get; set; } = DefaultDoomLoopNudgeThreshold;

    /// <summary>Consecutive identical or failing steps before circuit-breaking the turn (<c>0</c> disables).</summary>
    public int DoomLoopBreakThreshold { get; set; } = DefaultDoomLoopBreakThreshold;

    /// <summary>Default max agent-to-agent @mention hops in a normal shared room (<c>0</c> disables).</summary>
    public const int DefaultMaxAgentHops = 4;

    /// <summary>Max agent-to-agent @mention hops in a normal shared room (<c>Meshstead:Turns:MaxAgentHops</c>).</summary>
    public int MaxAgentHops { get; set; } = DefaultMaxAgentHops;

    /// <summary>Default max agent-to-agent @mention hops on a Kanban board card workflow (<c>0</c> disables).</summary>
    public const int DefaultMaxBoardCardAgentHops = 12;

    /// <summary>Max agent-to-agent @mention hops on a Kanban board card workflow (<c>Meshstead:Turns:MaxBoardCardAgentHops</c>).</summary>
    public int MaxBoardCardAgentHops { get; set; } = DefaultMaxBoardCardAgentHops;

    /// <summary>How long after a decision its tool calls may still start. Past it, a call that changes anything is not run.</summary>
    public static readonly TimeSpan DefaultToolStartWindow = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The <see cref="ExecuteTool"/> handler's execution limit: the backstop above the longest tool (630 s). Wolverine
    /// sets it per message type, not per queue, so it sits above ordinary tools too; what holds an ordinary tool to its
    /// own timeout is the tool handler's own token and wait, not this.
    /// </summary>
    public static readonly TimeSpan ToolExecutionLimit = TimeSpan.FromSeconds(660);

    /// <summary>
    /// The longest an ordinary tool call's handler runs: the 60 s an ordinary tool may declare, and headroom. A step
    /// whose calls are all ordinary keeps today's lease (<see cref="LeaseProblem"/>).
    /// </summary>
    public static readonly TimeSpan OrdinaryCallLimit = TimeSpan.FromSeconds(90);

    /// <summary>What a step's or a grant's <c>CallsEndBy</c> allows past a call's start window and budget.</summary>
    public static readonly TimeSpan CallMargin = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a step's tool calls have to start, from the decision that asked for them. It plus
    /// <see cref="OrdinaryCallLimit"/> must stay inside the lease, so no ordinary call can start after its turn could
    /// have been closed as interrupted (<see cref="LeaseProblem"/>; the host checks it at startup); a long call moves
    /// the lease itself (<see cref="TurnLease"/>). Tests shorten it.
    /// </summary>
    public TimeSpan ToolStartWindow { get; set; } = DefaultToolStartWindow;

    /// <summary>How long an approval may wait for a person by default: a day.</summary>
    public static readonly TimeSpan DefaultApprovalLifetime = TimeSpan.FromHours(24);

    /// <summary>
    /// How long a tool call may wait for a person's approval before it lapses and is declined
    /// (<c>Meshstead:Approvals:ExpireHours</c>). Tests change it.
    /// </summary>
    public TimeSpan ApprovalLifetime { get; set; } = DefaultApprovalLifetime;

    /// <summary>The longest an approval may be set to wait: thirty days. Anything longer is a mistake (and would overflow what counts from it).</summary>
    public static readonly TimeSpan MaxApprovalLifetime = TimeSpan.FromDays(30);

    /// <summary>
    /// Why the approval lifetime cannot hold, as one sentence naming the setting, or null when it can: it must be positive, and at most
    /// <see cref="MaxApprovalLifetime"/>.
    /// </summary>
    public string? ApprovalProblem() =>
        ApprovalLifetime <= TimeSpan.Zero
            ? $"Meshstead:Approvals:ExpireHours is {ApprovalLifetime.TotalHours:0.##}; it must be more than 0."
            : ApprovalLifetime > MaxApprovalLifetime ? ApprovalTooLong(ApprovalLifetime.TotalHours) : null;

    /// <summary>The sentence for an approval lifetime over <see cref="MaxApprovalLifetime"/>, naming the setting and the hours it holds.</summary>
    public static string ApprovalTooLong(double hours) =>
        $"Meshstead:Approvals:ExpireHours is {hours.ToString("G6", System.Globalization.CultureInfo.InvariantCulture)}; it must be at most {MaxApprovalLifetime.TotalHours:0} (30 days).";

    /// <summary>
    /// How long a turn's lease must last: the turn's timeout plus a minute of headroom. It runs from the
    /// turn's last activity (<see cref="Meshstead.Rooms.TurnRecord.LastActivityAt"/>), not from its start.
    /// </summary>
    public static TimeSpan Lease(TimeSpan timeout) => timeout + TimeSpan.FromSeconds(60);

    /// <summary>
    /// Why these limits cannot hold the lease invariant (an ordinary tool call that starts as late as
    /// <see cref="ToolStartWindow"/> allows, and runs for <see cref="OrdinaryCallLimit"/>, ends inside
    /// <see cref="Lease"/>), or that <see cref="MaxSteps"/> is below 1; null when neither.
    /// <para>
    /// The check is against an ordinary call, not <see cref="ToolExecutionLimit"/>. A long call needs no room in the
    /// lease: the step or grant that sends it stores when it must end (<c>CallsEndBy</c>), and <see cref="TurnLease"/>
    /// runs the lease to then. The 660 s backstop is Wolverine's execution timeout, which is set per message type
    /// (<c>StepTimeoutPolicy</c>), not per queue, so it also sits above ordinary tools; what bounds an ordinary tool at
    /// its own timeout is <c>ExecuteToolHandler</c>'s per-tool token and <c>WaitAsync</c>, as before.
    /// </para>
    /// </summary>
    public string? LeaseProblem()
    {
        if (MaxSteps < 1) return $"MaxSteps is {MaxSteps}; it must be at least 1.";
        if (ToolStartWindow + OrdinaryCallLimit < Lease(Timeout)) return null;
        var least = (int)Math.Floor((ToolStartWindow + OrdinaryCallLimit - Lease(TimeSpan.Zero)).TotalSeconds) + 1;
        return $"the timeout is {Timeout.TotalSeconds:0} s; it must be at least {least} s. A tool call may start up to "
            + $"{ToolStartWindow.TotalSeconds:0} s after the step that asked for it and run for up to {OrdinaryCallLimit.TotalSeconds:0} s, "
            + "and it must end inside the turn's lease (the timeout plus 60 s), or it could still be running after its turn was closed as interrupted.";
    }

    /// <summary>
    /// Why the configurable turn guards (wall-clock duration, token budget, doom-loop thresholds) cannot hold,
    /// naming the setting; null when valid.
    /// </summary>
    public string? GuardProblem()
    {
        if (MaxTurnDuration < TimeSpan.Zero)
            return $"Meshstead:Turns:MaxDurationSeconds is {MaxTurnDuration.TotalSeconds:0.##}; it must be 0 or more.";
        if (MaxTurnTokens < 0)
            return $"Meshstead:Turns:MaxTokens is {MaxTurnTokens}; it must be 0 or more.";
        if (DoomLoopNudgeThreshold < 0)
            return $"Meshstead:Turns:DoomLoopNudgeThreshold is {DoomLoopNudgeThreshold}; it must be 0 or more.";
        if (DoomLoopBreakThreshold < 0)
            return $"Meshstead:Turns:DoomLoopBreakThreshold is {DoomLoopBreakThreshold}; it must be 0 or more.";
        if (MaxAgentHops < 0)
            return $"Meshstead:Turns:MaxAgentHops is {MaxAgentHops}; it must be 0 or more.";
        if (MaxBoardCardAgentHops < 0)
            return $"Meshstead:Turns:MaxBoardCardAgentHops is {MaxBoardCardAgentHops}; it must be 0 or more.";
        return null;
    }
}
