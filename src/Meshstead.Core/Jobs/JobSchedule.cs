namespace Meshstead.Scheduling;

/// <summary>
/// When a job runs: either a five-field cron expression (<paramref name="Cron"/>) read in the job's zone, or a single moment
/// (<paramref name="Once"/>, an instant in UTC). Exactly one is set; <see cref="JobTimes.Parse"/> is the only maker.
/// </summary>
public sealed record JobSchedule(string? Cron, DateTimeOffset? Once);

/// <summary>
/// The cheap gate, exactly as in the approved call: up to three URLs to fetch and the script that reads what they returned.
/// </summary>
public sealed record JobCheck(List<string> Fetch, string? Script);
