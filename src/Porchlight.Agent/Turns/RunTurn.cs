namespace Porchlight.Turns;

/// <summary>Run one agent turn in response to a person's message. Processed sequentially per thread.</summary>
public sealed record RunTurn(Guid ThreadId, Guid TriggerMessageId);

/// <summary>Turn limits. A singleton so tests can shorten the timeout.</summary>
public sealed class TurnSettings
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);
    public const int HistoryLimit = 50;

    public TimeSpan Timeout { get; set; } = DefaultTimeout;
}
