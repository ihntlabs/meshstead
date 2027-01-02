namespace Meshstead.Orgs;

/// <summary>
/// What an admin did to the org: its jobs, or its workspace network. Members are only ever appended: the kind is stored as a number.
/// 5 and 6 (<c>MemoryReachEveryone</c>, <c>MemoryReachSaid</c>) were retired and are never reused.
/// <see cref="WorkspaceNetworkOn"/> and <see cref="WorkspaceNetworkOff"/> are what the admin set it to, and use no <see cref="OrgAudit.Subject"/>
/// or <see cref="OrgAudit.JobId"/>. The default (on, for an org that never had the switch touched) leaves no row.
/// </summary>
public enum OrgAuditKind
{
    JobsPaused = 0,
    JobsResumed = 1,
    JobPaused = 2,
    WorkspaceNetworkOn = 3,
    WorkspaceNetworkOff = 4,
    // 5 and 6 were retired; never reuse.
    WorkspaceNetworkAllowlist = 7,
    RecoveryInviteIssued = 8,
    OrgRenamed = 9,
    SystemEmailUpdated = 10,
    OAuthClientsUpdated = 11,
    CostGovernanceUpdated = 12,
    PersonalDevicesToggled = 13,
    SkillReviewModelUpdated = 14,
    LanBridgesToggled = 15,
    ExtensionPackInstalled = 16,
    ExtensionPackRemoved = 17,
    WorkspaceEgressGranted = 18,
    WorkspaceEgressGrantRevoked = 19,
    ToolOutputRetentionUpdated = 20,
    PersonErased = 21,
    AuditRetentionUpdated = 22,
    PersonTotpReset = 23,
    OllamaModelPullStarted = 24,
    OllamaModelPullCancelled = 25,
    OllamaModelRemoved = 26,
}

/// <summary>
/// One admin act on the org, for admins to read: the org's switch for all jobs turned off or on, one job paused, or the org's workspace
/// network turned on or off.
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
