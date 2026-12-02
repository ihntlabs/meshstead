namespace Meshstead.Delivery;

/// <summary>
/// Minimal contract for an outbound delivery channel (<c>"web-push"</c>, <c>"telegram"</c>, ...).
/// Core delivery records a <see cref="ChannelDeliveryStatus"/> entry per channel key, keeping
/// channels cleanly isolated from turns, rooms, and jobs.
/// </summary>
public interface IDeliveryChannel
{
    /// <summary>Stable channel identifier, such as <c>"web-push"</c> or <c>"telegram"</c>.</summary>
    string ChannelId { get; }
}
