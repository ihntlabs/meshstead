namespace Meshstead.Delivery;

/// <summary>
/// What earned a notification for a person. Stored on <see cref="Delivery"/> and carried on <c>RequestDelivery</c>.
/// </summary>
public enum DeliveryKind
{
    /// <summary>An agent's reply to a person's message when that person is not actively viewing the chat.</summary>
    AgentReply,
    /// <summary>A job's scheduled reply, check output, or final "as you set it" one-shot reminder.</summary>
    JobPost,
    /// <summary>A pending approval card waiting on the person.</summary>
    ApprovalRequested,
    /// <summary>A job outage, recovery, or over-budget notice.</summary>
    JobNotice,
}

/// <summary>How delivery progressed on a single outbound channel.</summary>
public enum ChannelDeliveryState
{
    Pending,
    Sent,
    Failed,
    Skipped,
}
