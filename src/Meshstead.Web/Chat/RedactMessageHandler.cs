using Marten;
using Marten.Events;
using Marten.Events.Archiving;
using Meshstead.Delivery;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Chat;

/// <summary>
/// Redacts deleted or superseded edited message text in Marten's <c>mt_events</c> table using event data masking,
/// and removes or updates any persisted <see cref="Meshstead.Delivery.Delivery"/> rows for the message.
/// </summary>
public static class RedactMessageHandler
{
    public static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(10),
        TimeSpan.FromHours(1),
    ];

    public static void Configure(HandlerChain chain) =>
        chain.OnException(DatabaseFaults.IsTransient, "a transient database fault")
            .RetryWithCooldown(TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1))
            .Then.ScheduleRetry(RetryDelays);

    public static async Task<MessageRedactionPlan> LoadAsync(
        RedactMessage cmd,
        IQuerySession query,
        CancellationToken ct)
    {
        var events = await query.Events.QueryAllRawEvents()
            .Where(e => e.MaybeArchived()
                && e.StreamId == cmd.ThreadId
                && e.EventTypesAre(typeof(MessagePosted), typeof(MessageEdited), typeof(MessageDeleted), typeof(MessageSuperseded)))
            .OrderBy(e => e.Version)
            .ToListAsync(ct);

        return MessageRedaction.Plan(events, cmd.MessageId);
    }

    // Idiom deviation: async HandleAsync because Marten's IDocumentStore.Advanced.ApplyEventDataMasking opens and commits its own
    // LightweightSession before Wolverine commits the returned IMartenOp. That ordering is safe on retry: masking only clears text,
    // event sequence numbers never change, and MessageRedaction.Plan recomputes from live state and skips already-empty text.
    public static async Task<IMartenOp> HandleAsync(
        RedactMessage cmd,
        MessageRedactionPlan plan,
        IDocumentStore store,
        CancellationToken ct)
    {
        if (plan.SequencesToMask.Count > 0)
        {
            await store.Advanced.ApplyEventDataMasking(
                m => m.IncludeStream(cmd.ThreadId, e => plan.SequencesToMask.Contains(e.Sequence)),
                ct);
        }

        if (plan.IsDeleted)
        {
            return MartenOps.DeleteWhere<Meshstead.Delivery.Delivery>(
                d => d.ThreadId == cmd.ThreadId && d.MessageId == cmd.MessageId);
        }

        if (plan.LatestEditedText is not null)
        {
            var preview = DeliveryText.PlainPreview(plan.LatestEditedText);
            return MartenOps.PatchWhere<Meshstead.Delivery.Delivery>(
                d => d.ThreadId == cmd.ThreadId && d.MessageId == cmd.MessageId,
                x => x.Set(d => d.Body, preview));
        }

        return MartenOps.Nothing();
    }
}
