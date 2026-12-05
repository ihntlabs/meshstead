using Wolverine.Attributes;

namespace Meshstead.Jobs;

/// <summary>
/// Evaluates a job's mail/calendar arrival trigger on the <c>job-checks</c> queue and replies with <see cref="ArrivalCheckDone"/>.
/// </summary>
[MessageIdentity("meshstead.job.run-arrival-check.v1")]
public sealed record RunArrivalCheck(
    Guid JobId,
    Guid RunId,
    Guid OrgId,
    Guid Owner,
    string Scope,
    Guid? TurnId,
    string? Digest,
    int Source,
    int Mode,
    Guid? AccountId,
    string? Folder,
    string? FromFilter,
    string? SubjectFilter,
    bool UnreadOnly,
    int LookaheadHours,
    DateTimeOffset? LastCheckedAt,
    string? LastCursor,
    List<string>? SeenKeys,
    string? Agent = null,
    bool SharedRoom = false);

/// <summary>
/// Result of evaluating a job's mail/calendar arrival trigger, routed to the <c>jobs</c> queue (<see cref="IJobMessage"/>).
/// </summary>
[MessageIdentity("meshstead.job.arrival-check-done.v1")]
public sealed record ArrivalCheckDone(
    Guid JobId,
    Guid RunId,
    string? Output,
    DateTimeOffset? CheckedAt = null,
    string? UpdatedCursor = null,
    List<string>? UpdatedSeenKeys = null,
    bool ForceWake = false,
    string? Fault = null,
    string? Error = null,
    string? Source = null) : IJobMessage;

/// <summary>
/// Inbound notification (e.g. webhook/push or manual poll) that new mail or calendar activity may have arrived on
/// <paramref name="AccountId"/> for <paramref name="Owner"/> in <paramref name="OrgId"/>.
/// </summary>
[MessageIdentity("meshstead.mail-cal.account-activity.v1")]
public sealed record MailCalAccountActivity(
    Guid OrgId,
    Guid Owner,
    Guid AccountId,
    DateTimeOffset ObservedAt,
    bool SharedAccount = false);
