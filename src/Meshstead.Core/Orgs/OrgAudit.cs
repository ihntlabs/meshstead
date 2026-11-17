namespace Meshstead.Orgs;

/// <summary>What an admin did to the org's jobs. Members are only ever appended: the kind is stored as a number.</summary>
public enum OrgAuditKind { JobsPaused, JobsResumed, JobPaused }

/// <summary>
/// One admin act on the org's jobs, for admins to read: the org's switch for all jobs turned off or on, or one job paused.
/// Ids only, never a name, a title or text. Kept after a person leaves.
/// <para>
/// <see cref="Subject"/> is whose thing it was done to (a job's owner) and <see cref="JobId"/> is the job acted on. Both are used by
/// one kind only, <see cref="OrgAuditKind.JobPaused"/>; they are null for the switch.
/// </para>
/// <para>
/// Rule for later kinds: a later kind reuses <see cref="Subject"/> for whom it touched and adds no more nullable columns. A kind that
/// needs other ids gets its own record.
/// </para>
/// </summary>
public sealed class OrgAudit
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public OrgAuditKind Kind { get; set; }
    public Guid Actor { get; set; }
    public Guid? Subject { get; set; }
    public Guid? JobId { get; set; }
    public DateTimeOffset At { get; set; }

    /// <summary>One audit record, built and not stored, with a fresh id (as <c>RoomRecords.For</c> builds a room's).</summary>
    public static OrgAudit Of(Guid orgId, OrgAuditKind kind, Guid actor, DateTimeOffset at, Guid? subject = null, Guid? jobId = null) =>
        new() { Id = Guid.NewGuid(), OrgId = orgId, Kind = kind, Actor = actor, Subject = subject, JobId = jobId, At = at };
}
