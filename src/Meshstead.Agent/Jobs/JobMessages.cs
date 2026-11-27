using Wolverine.Attributes;

namespace Meshstead.Jobs;

// Every local queue is durable, so these are stored by name until handled: each carries a versioned alias, so renaming or moving the
// type does not strand one already queued.

// IJobMessage, the contract every one of these carries, is in Meshstead.Messages (JobCheckMessages.cs), beside the check's messages,
// which the tools module sends and so cannot see this assembly.

/// <summary>
/// The minute's sweep (the recurring schedule <c>jobs-tick</c>). <paramref name="Occurrence"/> is the schedule's occurrence, for the
/// log line only: what is due is read against the clock, never against it.
/// </summary>
[MessageIdentity("meshstead.job.tick.v1")]
public sealed record JobsTick(DateTimeOffset Occurrence);

/// <summary>Claims one job the tick found due, or whose run's lease has lapsed: one version-checked commit.</summary>
[MessageIdentity("meshstead.job.claim.v1")]
public sealed record ClaimJob(Guid JobId) : IJobMessage;

/// <summary>Runs the claimed run <paramref name="RunId"/> of a job: decided on arrival, against the job as it is then.</summary>
[MessageIdentity("meshstead.job.run.v1")]
public sealed record RunJob(Guid JobId, Guid RunId) : IJobMessage;

/// <summary>
/// A job's turn ended (published by <c>TurnWriter</c> in the commit that ended it). Keyed by the turn, which is what the writer knows;
/// acted on only while it is the job's current run's turn. <paramref name="Ending"/> is one of <see cref="JobEndings"/>.
/// <paramref name="MessageId"/> is the reply the turn posted, when it posted one.
/// </summary>
[MessageIdentity("meshstead.job.run-ended.v1")]
public sealed record JobRunEnded(Guid JobId, Guid TurnId, string Ending, Guid? MessageId = null) : IJobMessage;

/// <summary>
/// An admin paused a job of another person's (<c>POST /api/admin/jobs/{jobId}/pause</c>, cascaded in the commit that paused it):
/// <paramref name="By"/> is the admin and <paramref name="At"/> when. Its handler tells the job's owner in their Briefs &amp; alerts chat,
/// while the job is still paused by that admin.
/// </summary>
[MessageIdentity("meshstead.job.paused-by-admin.v1")]
public sealed record JobPausedByAdmin(Guid JobId, Guid By, DateTimeOffset At) : IJobMessage;

/// <summary>How a job's turn ended, as <see cref="JobRunEnded.Ending"/> says it.</summary>
public static class JobEndings
{
    /// <summary>It posted its reply (<c>TurnCompleted</c>).</summary>
    public const string Completed = "completed";

    /// <summary>
    /// It had nothing to say (<c>TurnPassed</c>). A job's turn is a named one, so the only pass it can make is the
    /// <see cref="JobTools.Silent"/> reply (<c>TurnPassed(turn, JobTools.SilentReason)</c>, DecideNextHandler).
    /// </summary>
    public const string Silent = "silent";

    /// <summary>It failed (<c>TurnFailed</c>), an interrupted turn included, or a person stopped it.</summary>
    public const string Failed = "failed";

    /// <summary>
    /// How a run whose turn passed ended: <see cref="Silent"/> for its <c>[SILENT]</c>, but <see cref="Failed"/> when a person stopped it
    /// (<see cref="Meshstead.Rooms.StopReasons.Stopped"/>): a stopped run never said nothing changed, so it must not move the job past what it saw.
    /// </summary>
    public static string ForPass(string? reason) => reason == Meshstead.Rooms.StopReasons.Stopped ? Failed : Silent;
}
