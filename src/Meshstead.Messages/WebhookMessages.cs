using Wolverine.Attributes;

namespace Meshstead.Jobs;

/// <summary>Published by <c>POST /api/webhooks/{slug}</c> inside the Marten outbox after signature + replay verification.</summary>
[MessageIdentity("meshstead.webhooks.inbound-received.v1")]
public sealed record InboundWebhookReceived(
    Guid OrgId,
    Guid WebhookId,
    Guid PayloadId,
    string ReceiptId,
    string EventType,
    DateTimeOffset ReceivedAt);

/// <summary>Fanned out per matching active webhook Arrival Job on <see cref="JobRuns"/>.</summary>
[MessageIdentity("meshstead.webhooks.deliver-to-job.v1")]
public sealed record DeliverWebhookToJob(
    Guid JobId,
    Guid OrgId,
    Guid WebhookId,
    Guid PayloadId,
    string ReceiptId,
    string EventType,
    DateTimeOffset ReceivedAt) : IJobMessage;

/// <summary>Periodic hourly cleanup of expired webhook delivery receipts, payload docs, and rotation overlap secrets.</summary>
[MessageIdentity("meshstead.webhooks.sweep-expired.v1")]
public sealed record SweepExpiredWebhooks(DateTimeOffset Occurrence)
{
    public const string ScheduleName = "sweep-expired-webhooks";
}
