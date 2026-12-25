using Meshstead.Messages;

namespace Meshstead.Tools;

/// <summary>
/// The record that a call which changes something has been started, and (once it has finished) what it answered.
/// <see cref="Id"/> is <c>"{turnId:N}:{callId}"</c>: the business key that keeps a write from running twice when
/// its message is delivered again. Calls that only read leave no run behind; they are simply run again.
/// </summary>
public sealed class ToolRun
{
    public string Id { get; set; } = "";
    public Guid? ThreadId { get; set; }
    public string Tool { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }

    /// <summary>Null while the call is running, or if the process stopped before it finished.</summary>
    public DateTimeOffset? FinishedAt { get; set; }

    /// <summary>What the call answered, given again to any later delivery of the same call.</summary>
    public ToolExecuted? Reply { get; set; }

    public static string IdFor(Guid turnId, string callId) => $"{turnId:N}:{callId}";
}
