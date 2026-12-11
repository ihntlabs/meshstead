using Marten.Schema;
using Meshstead.Rooms;

namespace Meshstead.Jobs;

/// <summary>
/// Where a job stands. Stored as a number on <see cref="Job"/>: members are only ever added at the end.
/// </summary>
public enum JobState { On, Paused, Done }

/// <summary>The outcomes a run can end in, as stored on <see cref="JobLast.Outcome"/>. "Late" is shown from the times, never stored.</summary>
public static class JobOutcomes
{
    public const string Posted = "posted";
    public const string NothingNew = "nothing-new";
    public const string Failed = "failed";
    public const string OverBudget = "over-budget";
    public const string SkippedBusy = "skipped-busy";
}

/// <summary>
/// The overlap lock and the run lease: set when a tick claims the job, cleared when the run ends. <paramref name="RunId"/> is
/// <see cref="JobIds.RunId"/> (or <see cref="JobIds.ManualRunId"/>); <paramref name="DueAt"/> is the time the run was due for, which a
/// one-shot's retries keep; <paramref name="SeenDigest"/> is the check's output hash, held until the run is accepted.
/// <paramref name="ClaimedAt"/> moves on with every lease; <paramref name="ClaimedFirstAt"/> is when this run was claimed and never
/// moves, so a run's age is counted from it (a job claimed late keeps its old due time). Null on a run stored before it was kept, whose
/// age is then counted from <paramref name="DueAt"/>.
/// </summary>
public sealed record JobRun(Guid RunId, DateTimeOffset DueAt, DateTimeOffset ClaimedAt, Guid? TurnId, string? SeenDigest,
    DateTimeOffset? ClaimedFirstAt = null, Guid? ThreadId = null);

/// <summary>One completed or failed run of a job, kept in <see cref="Job.RecentRuns"/> (bounded to <see cref="JobLimits.MaxRecentRuns"/>).</summary>
public sealed record JobRunRecord(
    Guid RunId,
    DateTimeOffset DueAt,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    string Outcome,
    Guid? RoomId,
    Guid? ThreadId,
    Guid? TurnId,
    Guid? MessageId,
    long TokensUsed,
    string? Error);

/// <summary>The last run's result. <paramref name="Error"/> is a fixed sentence from code, never text from a page or a model.</summary>
public sealed record JobLast(DateTimeOffset DueAt, DateTimeOffset RanAt, string Outcome, Guid? MessageId, string? Error,
    Guid? RoomId = null, Guid? ThreadId = null, Guid? TurnId = null, long TokensUsed = 0, DateTimeOffset? EndedAt = null);

/// <summary>
/// A scheduled job: one person's standing instruction to one agent, run on time in the person's zone. The chat is the history, so
/// there is no run table. Read only through <see cref="JobStore"/>, which applies the owner and the org; never loaded by a Wolverine
/// attribute. Optimistic: two writers of one job conflict, and <see cref="Version"/> is what an update card is bound to.
/// </summary>
public sealed class Job
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    /// <summary>The person the job acts for, and the only one who may see or change it.</summary>
    public Guid Owner { get; set; }
    /// <summary>The <see cref="AgentId"/> of the agent that runs it.</summary>
    public string Agent { get; set; } = "";
    /// <summary>Free text, copied into every post so old posts keep it.</summary>
    public string Name { get; set; } = "";

    public JobSchedule Schedule { get; set; } = new(null, null);
    /// <summary>The owner's zone when the job was made, as a time zone id. Stored: a later change of zone does not move the job.</summary>
    public string TimeZone { get; set; } = "";
    /// <summary>
    /// What the agent does each run, confirmed on the card, or written from the owner's own words in a clean private chat (a plain job, friction slice 2). Null: the job
    /// posts the check's output, with no model.
    /// </summary>
    public string? Instruction { get; set; }
    public JobCheck? Check { get; set; }
    /// <summary>Optional mail/calendar arrival or sweep trigger (Phase 4a).</summary>
    public JobArrivalTrigger? Arrival { get; set; }

    public JobState State { get; set; } = JobState.On;
    /// <summary>The person who paused it; null when the system did.</summary>
    public Guid? PausedBy { get; set; }
    public string? PausedWhy { get; set; }
    public DateTimeOffset? DoneAt { get; set; }
    /// <summary>UTC, computed by code only (<see cref="JobTimes.Next"/>). Null for a one-shot once it is claimed.</summary>
    public DateTimeOffset? NextRunAt { get; set; }
    /// <summary>A one-shot's position on its retry ladder, kept between runs.</summary>
    public int Attempt { get; set; }

    public JobRun? Run { get; set; }
    public JobLast? Last { get; set; }
    /// <summary>Most recent runs, newest first, bounded to <see cref="JobLimits.MaxRecentRuns"/>.</summary>
    public List<JobRunRecord> RecentRuns { get; set; } = [];
    /// <summary>
    /// Whether this job's posts and approval cards notify the owner (defaults to <c>true</c>, including for jobs stored before
    /// this field existed). Changed only by the owner on the Jobs page; never set by a tool or model-proposed card.
    /// </summary>
    public bool Notify { get; set; } = true;
    /// <summary>
    /// Whether this job's runs auto-approve eligible tool calls on the owner's own resources without parking on a card
    /// (defaults to <c>false</c>). Changed only by the owner on the Jobs page; reset to <c>false</c> when the job's
    /// instruction or check changes.
    /// </summary>
    public bool Yolo { get; set; }

    /// <summary>
    /// Whether this job's unattended runs are explicitly allowed to push to protected/default branches, merge PRs, create releases,
    /// or invoke repo-write provider APIs (defaults to <c>false</c>). Changed only by the owner via HTTP; reset to <c>false</c>
    /// whenever the job's instruction, check, arrival trigger, or target room changes.
    /// </summary>
    public bool AllowCodeShip { get; set; }

    public bool MayAllowCodeShip => Arrival?.Source != JobArrivalSource.Webhook;
    public bool MayEnableYolo => Arrival?.Source != JobArrivalSource.Webhook;

    /// <summary>
    /// When <c>true</c>, any tool call during an unattended run that is not already covered by an allowance/yolo and would
    /// otherwise park on an approval card is immediately denied so the agent can carry on without blocking overnight.
    /// </summary>
    public bool DenyAndCarryOn { get; set; }

    /// <summary>
    /// Optional shared room id where this job runs and posts. When null, the job runs in the owner's private room with
    /// <see cref="Agent"/>.
    /// </summary>
    public Guid? TargetRoomId { get; set; }

    /// <summary>The room id this job runs and posts in (either <see cref="TargetRoomId"/> or the owner's private room).</summary>
    public Guid EffectiveRoomId(AgentId agentId) => TargetRoomId ?? Room.PrivateRoomId(new PersonId(Owner), agentId);

    /// <summary>
    /// Names of the owner's saved <see cref="Meshstead.Secrets.UserSecret"/> entries pre-authorized for this job's unattended runs.
    /// Changed only by the owner on the Jobs page; cleared whenever the job's instruction or check changes.
    /// </summary>
    public List<string> Secrets { get; set; } = [];
    /// <summary>The job's own faults in a row; five pause it.</summary>
    public int FaultStreak { get; set; }
    /// <summary>The last accepted check output's hash, and when it changed.</summary>
    public string? Digest { get; set; }
    public DateTimeOffset? DigestAt { get; set; }
    /// <summary>Input plus output tokens of this job's calls on <see cref="TokensDay"/>.</summary>
    public long TokensToday { get; set; }
    /// <summary>The day, in the owner's zone, that <see cref="TokensToday"/> counts.</summary>
    public DateOnly? TokensDay { get; set; }

    /// <summary>Marten's version (a Guid). An update card is bound to it; two writers of one job conflict on it.</summary>
    [Version]
    public Guid Version { get; set; }
}
