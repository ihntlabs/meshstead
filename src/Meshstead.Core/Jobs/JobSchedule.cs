namespace Meshstead.Jobs;

/// <summary>
/// When a job runs: either a five-field cron expression (<paramref name="Cron"/>) read in the job's zone, or a single moment
/// (<paramref name="Once"/>, an instant in UTC). Exactly one is set; <see cref="JobTimes.Parse"/> is the only maker.
/// </summary>
public sealed record JobSchedule(string? Cron, DateTimeOffset? Once);

/// <summary>
/// The cheap gate, exactly as in the approved call: up to three URLs to fetch and the script that reads what they returned.
/// </summary>
public sealed record JobCheck(List<string> Fetch, string? Script);

/// <summary>Which source(s) an arrival trigger inspects.</summary>
public enum JobArrivalSource
{
    Mail = 0,
    Calendar = 1,
    MailAndCalendar = 2,
    Webhook = 3,
}

/// <summary>
/// Whether an arrival-triggered job wakes only when new/changed items arrive (<see cref="OnArrival"/>, suppressing empty ticks as
/// <c>[SILENT]</c>) or always builds fresh mail/calendar context on every run (<see cref="Always"/>, e.g. a scheduled morning brief).
/// </summary>
public enum JobArrivalMode
{
    OnArrival = 0,
    Always = 1,
}

/// <summary>
/// Mail/calendar arrival or sweep trigger on a <see cref="Job"/>. When set alongside a cron schedule, the mail/calendar context is
/// gathered before each run; when set with an empty <see cref="JobSchedule"/>, the job runs purely on its arrival cadence or webhook/poll
/// notifications.
/// </summary>
public sealed record JobArrivalTrigger(
    JobArrivalSource Source,
    JobArrivalMode Mode = JobArrivalMode.OnArrival,
    Guid? AccountId = null,
    string? Folder = null,
    string? FromFilter = null,
    string? SubjectFilter = null,
    bool UnreadOnly = true,
    int LookaheadHours = 24,
    int PollIntervalMinutes = 5,
    DateTimeOffset? LastCheckedAt = null,
    string? LastCursor = null,
    List<string>? SeenKeys = null,
    Guid? WebhookId = null,
    string? EventFilter = null);
