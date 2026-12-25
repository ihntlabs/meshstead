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

    /// <summary>
    /// Why a job is off when an admin paused it (<c>POST /api/admin/jobs/{jobId}/pause</c>), shown to its owner on the Jobs page. It is the
    /// only way an admin's pause differs from an owner's, besides who is in <see cref="Job.PausedBy"/>: nothing decides by it, and
    /// <see cref="Resume"/> clears it as it clears any pause, so the owner can resume at once.
    /// </summary>
    public const string PausedByAdmin = "Paused by an admin.";

    /// <summary>Pure guard for <see cref="ApplyPause"/>. Returns a refusal sentence or null.</summary>
    public static string? WhyNotPause(Job job) =>
        job.State != JobState.On ? "The job isn't on." : null;

    /// <summary>Applies the pause transition to <paramref name="job"/> (call <see cref="WhyNotPause"/> first).</summary>
    public static Job ApplyPause(Job job, Guid? by, string why)
    {
        job.State = JobState.Paused;
        job.PausedBy = by;
        job.PausedWhy = why;
        return job;
    }

    /// <summary>Turns an on job off. <paramref name="by"/> is the person, or null when the system pauses it (the owner left).</summary>
    public static (Job? Job, string? Refusal) Pause(Job job, Guid? by, string why) =>
        WhyNotPause(job) is { } refusal ? (null, refusal) : (ApplyPause(job, by, why), null);

    /// <summary>Pure guard for <see cref="ApplyResume"/>. Returns a refusal sentence or null.</summary>
    public static string? WhyNotResume(Job job, DateTimeOffset now) =>
        WhyNotResume(job, now, out _);

    /// <summary>Pure guard for <see cref="ApplyResume"/> that also yields the computed next run time.</summary>
    public static string? WhyNotResume(Job job, DateTimeOffset now, out DateTimeOffset? nextRunAt)
    {
        nextRunAt = null;
        if (job.State != JobState.Paused) return "The job isn't paused.";
        var isPushOnlyWebhook = job.Schedule.Cron is null && job.Schedule.Once is null && job.Arrival?.Source == JobArrivalSource.Webhook;
        var next = isPushOnlyWebhook ? (DateTimeOffset?)null : JobTimes.Next(job, now);
        if (!isPushOnlyWebhook && next is null) return TimePassed;
        nextRunAt = next;
        return null;
    }

    /// <summary>Applies the resume transition to <paramref name="job"/> (call <see cref="WhyNotResume(Job, DateTimeOffset)"/> first).</summary>
    public static Job ApplyResume(Job job, DateTimeOffset now)
    {
        var isPushOnlyWebhook = job.Schedule.Cron is null && job.Schedule.Once is null && job.Arrival?.Source == JobArrivalSource.Webhook;
        job.State = JobState.On;
        job.PausedBy = null;
        job.PausedWhy = null;
        job.NextRunAt = isPushOnlyWebhook ? null : JobTimes.Next(job, now);
        job.FaultStreak = 0;
        job.Attempt = 0;
        return job;
    }

    /// <summary>
    /// Turns a paused job back on. Its next run is the first one strictly after <paramref name="now"/>: nothing that came due
    /// while it was paused runs. It starts fresh, with no faults counted and no retry rung.
    /// </summary>
    public static (Job? Job, string? Refusal) Resume(Job job, DateTimeOffset now) =>
        WhyNotResume(job, now) is { } refusal ? (null, refusal) : (ApplyResume(job, now), null);

    /// <summary>Pure guard for <see cref="ApplyRunNow"/>. Returns a refusal sentence or null.</summary>
    public static string? WhyNotRunNow(Job job, bool orgPaused)
    {
        if (orgPaused) return "Jobs are paused for everyone.";
        if (job.Arrival?.Source == JobArrivalSource.Webhook)
            return "Webhook jobs run automatically when a webhook arrives.";
        if (job.Run is not null) return "It's already running.";
        if (job.State == JobState.Paused) return "Resume it first.";
        if (job.State == JobState.Done) return "That job has already run. Make a new one to run it again.";
        return null;
    }

    /// <summary>Applies the run-now claim to <paramref name="job"/> (call <see cref="WhyNotRunNow"/> first).</summary>
    public static Job ApplyRunNow(Job job, DateTimeOffset now)
    {
        if (IsDue(job, now))
        {
            TakeDue(job, now);
            return job;
        }

        job.Run = new JobRun(JobIds.ManualRunId(job, now), DueAt: now, ClaimedAt: now, TurnId: null, SeenDigest: null, ClaimedFirstAt: now);
        return job;
    }

    /// <summary>
    /// Claims a run now. The caller sends the run. Refused for everyone while the org's jobs are paused, while a run is under way, and
    /// unless the job is on. A job that is not due keeps its schedule and runs under a run id of its own. A job that is due takes its
    /// due run (<see cref="IsDue"/>, <see cref="TakeDue"/>), the one rule the tick's claim uses too, so the tick finds nothing left
    /// due and the job does not run twice.
    /// </summary>
    public static (Job? Job, string? Refusal) RunNow(Job job, DateTimeOffset now, bool orgPaused) =>
        WhyNotRunNow(job, orgPaused) is { } refusal ? (null, refusal) : (ApplyRunNow(job, now), null);

    /// <summary>
    /// Whether the job has a run to take now: its next run has come, or it is a one-shot whose own time has passed (a one-shot that
    /// failed and waits on its retry is still the same reminder, so running it now is the retry, not a second post).
    /// </summary>
    public static bool IsDue(Job job, DateTimeOffset now) =>
        job.NextRunAt is { } next && (next <= now || job.Schedule.Once is { } once && once <= now);

    /// <summary>
    /// Takes the run that is due, and is the one rule for it: the tick's claim and "run now" both call this. The run is
    /// <see cref="JobIds.RunId"/> from the due time and the attempt, claimed now (its first claim too). The due time is the next run's,
    /// except for a retry on a one-shot's ladder (<see cref="Job.Attempt"/> above 0), which keeps the one-shot's own time so its
    /// lateness is shown from that; its attempt makes the run new. The next run moves to the first time strictly after now, so a job
    /// missed while the app was down runs once (none for a one-shot, which has nothing left). Needs a job that has a next run.
    /// </summary>
    public static JobRun TakeDue(Job job, DateTimeOffset now)
    {
        var next = job.NextRunAt ?? throw new InvalidOperationException("The job has no run to take.");
        var dueAt = job.Attempt > 0 && job.Schedule.Once is { } once ? once : next;
        job.Run = new JobRun(JobIds.RunId(job, dueAt, job.Attempt), dueAt, ClaimedAt: now, TurnId: null, SeenDigest: null, ClaimedFirstAt: now);
        job.NextRunAt = JobTimes.Next(job, now);
        return job.Run;
    }
}
