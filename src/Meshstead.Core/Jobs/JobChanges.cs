namespace Meshstead.Jobs;

/// <summary>
/// Pause, resume and run-now, in one place: the agent's tool and the Jobs page both call these, so a rule is written once. Each
/// changes the job it is given and returns it, or returns a sentence for the person and leaves the job as it was. None reads or
/// writes the store; the caller saves.
/// </summary>
public static class JobChanges
{
    /// <summary>What <see cref="Resume"/> says to a paused one-shot whose time has passed. The Jobs page shows it as it is, from the row.</summary>
    public const string TimePassed = "It can't be resumed because its time has already passed. Make a new job to run it again.";

    /// <summary>Turns an on job off. <paramref name="by"/> is the person, or null when the system pauses it (the owner left).</summary>
    public static (Job? Job, string? Refusal) Pause(Job job, Guid? by, string why)
    {
        if (job.State != JobState.On) return (null, "The job isn't on.");

        job.State = JobState.Paused;
        job.PausedBy = by;
        job.PausedWhy = why;
        return (job, null);
    }

    /// <summary>
    /// Turns a paused job back on. Its next run is the first one strictly after <paramref name="now"/>: nothing that came due
    /// while it was paused runs. It starts fresh, with no faults counted and no retry rung.
    /// </summary>
    public static (Job? Job, string? Refusal) Resume(Job job, DateTimeOffset now)
    {
        if (job.State != JobState.Paused) return (null, "The job isn't paused.");
        if (JobTimes.Next(job.Schedule, job.TimeZone, now) is not { } next)
            return (null, TimePassed);

        job.State = JobState.On;
        job.PausedBy = null;
        job.PausedWhy = null;
        job.NextRunAt = next;
        job.FaultStreak = 0;
        job.Attempt = 0;
        return (job, null);
    }

    /// <summary>
    /// Claims a run now. The caller sends the run. Refused for everyone while the org's jobs are paused, while a run is under way, and
    /// unless the job is on. A job that is not due keeps its schedule and runs under a run id of its own. A job that is already due
    /// (its time has come and no tick has claimed it, such as one given back while jobs were paused) takes its due run, as the tick's
    /// claim would: the claim's run id, and the next run moved on to the first time strictly after now (none for a one-shot), so the
    /// tick finds nothing left due and the job does not run twice.
    /// </summary>
    public static (Job? Job, string? Refusal) RunNow(Job job, DateTimeOffset now, bool orgPaused)
    {
        if (orgPaused) return (null, "Jobs are paused for everyone.");
        if (job.Run is not null) return (null, "It's already running.");
        if (job.State == JobState.Paused) return (null, "Resume it first.");
        if (job.State == JobState.Done) return (null, "That job has already run. Make a new one to run it again.");

        if (job.NextRunAt is { } due && due <= now)
        {
            job.Run = new JobRun(JobIds.RunId(job, due, job.Attempt), DueAt: due, ClaimedAt: now, TurnId: null, SeenDigest: null, ClaimedFirstAt: now);
            job.NextRunAt = JobTimes.Next(job.Schedule, job.TimeZone, now);
            return (job, null);
        }

        job.Run = new JobRun(JobIds.ManualRunId(job, now), DueAt: now, ClaimedAt: now, TurnId: null, SeenDigest: null, ClaimedFirstAt: now);
        return (job, null);
    }
}
