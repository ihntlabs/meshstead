using Meshstead.Delivery;
using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>Queue names for outbound delivery orchestration and per-device dispatch.</summary>
public static class DeliveryQueues
{
    public const string Queue = "delivery";
}

/// <summary>
/// Emitted in the same commit/outbox as a message or approval card to decide whether a person should be notified.
/// </summary>
[MessageIdentity("meshstead.delivery.request.v1")]
public sealed record RequestDelivery(
    Guid OrgId,
    Guid PersonId,
    Guid RoomId,
    Guid ThreadId,
    string SourceKey,
    DeliveryKind Kind,
    Guid? MessageId = null,
    Guid? TurnId = null,
    string? CallId = null,
    Guid? JobId = null,
    bool IsAsSetReminder = false);

/// <summary>
/// Dispatches one encrypted Web Push notification for an already-authorized <see cref="DeliveryId"/> to one <see cref="DeviceId"/>.
/// Separating per device guarantees transient errors retry only that device without double-ringing healthy ones.
/// </summary>
[MessageIdentity("meshstead.delivery.web-push.v1")]
public sealed record SendWebPush(Guid DeliveryId, Guid DeviceId);

/// <summary>
/// Dispatches an already-authorized <see cref="DeliveryId"/> over one linked <see cref="AccountId"/> messaging channel.
/// </summary>
[MessageIdentity("meshstead.delivery.channel.v1")]
public sealed record SendChannelDelivery(Guid DeliveryId, Guid AccountId);

/// <summary>
/// Persists a channel outcome on <see cref="Delivery"/> separately from the external send so optimistic concurrency
/// retries on <see cref="Delivery"/> never re-send the external notification.
/// </summary>
[MessageIdentity("meshstead.delivery.record-channel-status.v1")]
public sealed record RecordDeliveryChannelStatus(
    Guid DeliveryId,
    string ChannelId,
    ChannelDeliveryState State,
    DateTimeOffset At,
    string? Error = null);

/// <summary>
/// Emitted when a Kanban card is assigned to a human person or commented on with a human assignee / @mentioned person.
/// </summary>
[MessageIdentity("meshstead.boards.card-delivery.v1")]
public sealed record RequestBoardCardDelivery(
    Guid OrgId,
    Guid BoardId,
    Guid CardId,
    Guid RecipientPersonId,
    string? ActorId,
    string ActorName,
    DeliveryKind Kind,
    string SourceKey,
    string CardTitle,
    int CardNumber,
    string PreviewText);

/// <summary>
/// Checks configured organization and per-person spend caps and sends operational alerts when thresholds are crossed.
/// When <see cref="OrgId"/> is <see cref="Guid.Empty"/>, sweeps every org with a configured spend cap.
/// </summary>
[MessageIdentity("meshstead.cost.check-alert.v1")]
public sealed record CheckOrgSpendAlert(Guid OrgId)
{
    public const string ScheduleName = "CheckOrgSpendAlert";
}
