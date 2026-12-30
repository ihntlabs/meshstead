using Wolverine.Attributes;

namespace Meshstead.Messages;

public enum SecurityAlertKind
{
    PasswordSet = 0,
    PasswordRemoved = 1,
    PasskeyAdded = 2,
    PasskeyRemoved = 3,
    EmailChanged = 4,
    RecoveryCompleted = 5,
    DevicePaired = 6,
    TotpEnabled = 7,
    TotpDisabled = 8,
    TotpRecoveryCodesRegenerated = 9,
    TotpResetByAdmin = 10,
}

[MessageIdentity("meshstead.system-email.send.v1")]
public sealed record SendSystemEmail(
    Guid OrgId,
    string ToEmail,
    string Subject,
    string Body,
    string? Category = null);

[MessageIdentity("meshstead.system-email.security-event.v1")]
public sealed record NotifySecurityEvent(
    Guid OrgId,
    Guid PersonId,
    SecurityAlertKind Kind,
    string? OldEmail = null);

[MessageIdentity("meshstead.system-email.admin-alert.v1")]
public sealed record SendAdminOperationalAlert(
    Guid OrgId,
    string Kind,
    string Subject,
    string Body);

[MessageIdentity("meshstead.system-email.offline-digest-tick.v1")]
public sealed record SweepOfflineEmailDigests(DateTimeOffset Occurrence)
{
    public const string ScheduleName = "SweepOfflineEmailDigests";
}

[MessageIdentity("meshstead.system-email.offline-digest.v1")]
public sealed record SendPersonOfflineDigest(
    Guid OrgId,
    Guid PersonId,
    DateTimeOffset AsOf);
