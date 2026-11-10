using Porchlight.Rooms;

namespace Porchlight.Turns;

/// <summary>
/// Run one agent's turn in response to a person's message. Processed sequentially per thread.
/// <see cref="NamedPlainly"/>: the agent was named without <c>@</c>, so it may be talked about.
/// </summary>
public sealed record RunTurn(Guid ThreadId, Guid TriggerMessageId, string Agent, TurnMode Mode = TurnMode.Required, bool NamedPlainly = false);

/// <summary>Turn limits. A singleton so tests can shorten the timeout and the commit delays.</summary>
public sealed class TurnSettings
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);
    public const int HistoryLimit = 50;

    public TimeSpan Timeout { get; set; } = DefaultTimeout;

    /// <summary>Waits between attempts to commit a finished reply that lost a lock race. Tests shorten them.</summary>
    public IReadOnlyList<TimeSpan> CommitDelays { get; set; } = CommitRetry.ProductionDelays;

    /// <summary>How long a turn's lease must last: the turn's timeout plus a minute of headroom.</summary>
    public static TimeSpan Lease(TimeSpan timeout) => timeout + TimeSpan.FromSeconds(60);
}
