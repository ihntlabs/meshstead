namespace Meshstead.Scheduling;

/// <summary>What a job may and may not do. Constants, not configuration.</summary>
public static class JobLimits
{
    /// <summary>The shortest gap between two runs of one job, anywhere in the next year.</summary>
    public static readonly TimeSpan Floor = TimeSpan.FromMinutes(5);

    /// <summary>How long a claimed run may go without ending before a tick takes the job back.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(15);

    /// <summary>The most jobs one tick claims; a restart after downtime is bounded by it.</summary>
    public const int TickBatch = 100;

    /// <summary>How long a job's check may run.</summary>
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromMinutes(2);
}

/// <summary>The one setting jobs have (<c>Meshstead:Jobs:DailyTokens</c>). No startup check: any number is a valid cap.</summary>
public sealed class JobSettings
{
    public const string Section = "Meshstead:Jobs";
    public const long DefaultDailyTokens = 100_000;

    /// <summary>Input plus output tokens one job may spend on one day in its owner's zone.</summary>
    public long DailyTokens { get; set; } = DefaultDailyTokens;
}
