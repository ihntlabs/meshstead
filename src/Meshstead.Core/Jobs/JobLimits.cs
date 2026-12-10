namespace Meshstead.Jobs;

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

    /// <summary>The most web addresses one check fetches (spec §2).</summary>
    public const int MaxCheckUrls = 3;

    /// <summary>The longest a check's script may be, in characters (Unicode scalar values): it is read in full on the job's card (spec §3).</summary>
    public const int MaxScriptChars = 8_000;

    /// <summary>The most of a check's output that is kept, hashed and read, in characters (spec §5).</summary>
    public const int MaxCheckOutputChars = 16_000;

    /// <summary>How many recent run records are kept on <see cref="Job.RecentRuns"/>.</summary>
    public const int MaxRecentRuns = 25;
}

/// <summary>The one setting jobs have (<c>Meshstead:Jobs:DailyTokens</c>). No startup check: any number is a valid cap.</summary>
public sealed class JobSettings
{
    public const string Section = "Meshstead:Jobs";
    /// <summary>
    /// One million. 100,000 was one browsing run: a job that opened a few pages spent its day's tokens in a single run, and a
    /// job that ran twice a day was over budget by lunch. The budget is checked once, before a run starts, and a run's tokens are added
    /// after its turn ends: it does not stop a run part-way. One run is bounded by <c>Meshstead:Turns:MaxSteps</c> and the model's
    /// window, so a run that starts just under the budget may spend far more than what is left.
    /// </summary>
    public const long DefaultDailyTokens = 1_000_000;

    /// <summary>Input plus output tokens one job may spend on one day in its owner's zone.</summary>
    public long DailyTokens { get; set; } = DefaultDailyTokens;
}
