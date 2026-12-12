namespace Meshstead.Delivery;

/// <summary>Outcome recorded per channel on a <see cref="Delivery"/>.</summary>
public sealed record ChannelDeliveryStatus(ChannelDeliveryState State, DateTimeOffset At, string? Error = null);

/// <summary>
/// A channel-agnostic notification intent targeting one person for one source event (a message or approval card).
/// Id is fixed by <see cref="DeliveryIds.For"/> so retried delivery decisions never create a second notification.
/// </summary>
public sealed class Delivery
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid PersonId { get; set; }
    public Guid RoomId { get; set; }
    public Guid ThreadId { get; set; }
    public Guid? BoardId { get; set; }
    public string SourceKey { get; set; } = "";
    public DeliveryKind Kind { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string Url { get; set; } = "";
    public Guid? MessageId { get; set; }
    public Guid? TurnId { get; set; }
    public string? CallId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Status per outbound channel (<c>"web-push"</c>, future <c>"telegram"</c>, etc.).</summary>
    public Dictionary<string, ChannelDeliveryStatus> Channels { get; set; } = [];
}
