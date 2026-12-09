using Marten;
using Meshstead.Delivery;
using Meshstead.Messages;
using Wolverine.Marten;

namespace Meshstead.Web.Delivery;

/// <summary>
/// Records a channel delivery status on <see cref="Meshstead.Delivery.Delivery"/> in its own transaction,
/// decoupled from the external push/channel send so optimistic concurrency retries never duplicate external sends.
/// </summary>
public static class RecordDeliveryChannelStatusHandler
{
    public static async Task<IMartenOp> Handle(
        RecordDeliveryChannelStatus cmd,
        IDocumentSession session,
        CancellationToken ct)
    {
        var delivery = await session.LoadAsync<Meshstead.Delivery.Delivery>(cmd.DeliveryId, ct);
        if (delivery is null)
            return MartenOps.Nothing();

        delivery.Channels[cmd.ChannelId] = new ChannelDeliveryStatus(cmd.State, cmd.At, cmd.Error);
        return MartenOps.Store(delivery);
    }
}
