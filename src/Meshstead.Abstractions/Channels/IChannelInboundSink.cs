namespace Meshstead.Channels;

/// <summary>Core sink receiving normalized inbound messages and button actions from any channel adapter.</summary>
public interface IChannelInboundSink
{
    Task HandleMessageAsync(ChannelInboundMessage message, CancellationToken ct);
    Task HandleActionAsync(ChannelInboundAction action, CancellationToken ct);
}
