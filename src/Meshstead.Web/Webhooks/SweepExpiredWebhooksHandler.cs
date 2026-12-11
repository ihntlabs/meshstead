using Marten;
using Meshstead.Connections;
using Meshstead.Jobs;
using Meshstead.Tools.Webhooks;
using Meshstead.Webhooks;
using Wolverine.Marten;

namespace Meshstead.Web.Webhooks;

/// <summary>Hourly cleanup of expired webhook delivery receipts, payload docs, and 24-hour secret rotation overlaps.</summary>
public static class SweepExpiredWebhooksHandler
{
    public static async Task<IReadOnlyList<IMartenOp>> Handle(
        SweepExpiredWebhooks _,
        IDocumentSession session,
        InboundWebhookStore webhookStore,
        TimeProvider clock,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        session.DeleteWhere<WebhookDeliveryReceipt>(r => r.ExpiresAt <= now);
        session.DeleteWhere<WebhookPayloadDoc>(p => p.ExpiresAt <= now);

        var overlaps = await webhookStore.FindExpiredOverlapsAsync(session, now, ct);
        var ops = new List<IMartenOp>(overlaps.Count * 2);
        foreach (var w in overlaps)
        {
            if (w.PreviousSecretBlobId is { } prevId)
                ops.Add(MartenOps.Delete<SecretBlob>(prevId));
            w.PreviousSecretBlobId = null;
            w.PreviousSecretExpiresAt = null;
            ops.Add(MartenOps.Update(w));
        }

        return ops;
    }
}
