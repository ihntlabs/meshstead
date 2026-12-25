using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>
/// Daily retention sweep for expired or completed operational records (deliveries, expired approvals/grants,
/// finished background process watches, and used/expired invites, channel link codes, and email verification tokens).
/// </summary>
[MessageIdentity("meshstead.lifecycle.sweep-expired-records.v1")]
public sealed record SweepExpiredRecords(DateTimeOffset Occurrence)
{
    public const string ScheduleName = "SweepExpiredRecords";
}
