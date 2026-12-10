using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>
/// Daily (the <see cref="ScheduleName"/> recurring schedule): delete <c>UserSession</c> documents whose sliding
/// <c>ExpiresAt</c> has passed. Idempotent: deleting what is not there is no change.
/// </summary>
[MessageIdentity("meshstead.auth.sweep-expired-user-sessions.v1")]
public sealed record SweepExpiredUserSessions(DateTimeOffset Occurrence)
{
    public const string ScheduleName = "sweep-expired-user-sessions";
}
