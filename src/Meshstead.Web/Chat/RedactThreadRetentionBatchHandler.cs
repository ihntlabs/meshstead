using JasperFx;
using Marten;
using Marten.Events;
using Marten.Events.Archiving;
using Marten.Exceptions;
using Meshstead.Messages;
using Meshstead.Rooms;
using Npgsql;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Chat;

/// <summary>
/// Masks expired message, turn, tool, steering, approval, checklist, compaction, and continuation payloads in Marten's
/// <c>mt_events</c> table for one bounded Mode B retention batch. Idempotent: re-running skips already-masked events.
/// </summary>
public static class RedactThreadRetentionBatchHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<StreamLockedException>()
            .Or<ConcurrencyException>()
            .Or<NpgsqlException>()
            .RetryWithCooldown(
                TimeSpan.FromMilliseconds(100),
                TimeSpan.FromMilliseconds(250),
                TimeSpan.FromMilliseconds(500),
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(5));

    public static async Task<IReadOnlySet<long>> LoadAsync(
        RedactThreadRetentionBatch cmd,
        IQuerySession query,
        CancellationToken ct)
    {
        if (cmd.MessageIds.Count == 0 && cmd.TurnIds.Count == 0 && cmd.SummaryIds.Count == 0)
            return new HashSet<long>();

        var events = await query.Events.QueryAllRawEvents()
            .Where(e => e.MaybeArchived()
                && e.StreamId == cmd.ThreadId
                && e.EventTypesAre(
                    typeof(MessagePosted),
                    typeof(MessageEdited),
                    typeof(TurnStepDecided),
                    typeof(ToolCallCompleted),
                    typeof(TurnPartAdded),
                    typeof(TurnSteered),
                    typeof(TurnChecklistUpdated),
                    typeof(ApprovalRequested),
                    typeof(TurnFailed),
                    typeof(TurnStepRetried),
                    typeof(ThreadCompacted),
                    typeof(ThreadContinuedFrom)))
            .OrderBy(e => e.Version)
            .ToListAsync(ct);

        return MessageRedaction.PlanRetentionBatch(
            events,
            cmd.MessageIds.ToHashSet(),
            cmd.TurnIds.ToHashSet(),
            cmd.SummaryIds.ToHashSet());
    }

    // Idiom deviation: async HandleAsync because Marten's IDocumentStore.Advanced.ApplyEventDataMasking opens and commits its own
    // LightweightSession. Safe on retry: masking is monotonic/idempotent, sequence numbers never change, and PlanRetentionBatch skips
    // already-masked events. All blob deletions are already queued in SweepRoomChatRetentionHandler before this message executes.
    public static async Task HandleAsync(
        RedactThreadRetentionBatch cmd,
        IReadOnlySet<long> sequences,
        IDocumentStore store,
        CancellationToken ct)
    {
        if (sequences.Count == 0)
            return;

        await store.Advanced.ApplyEventDataMasking(
            m => m.IncludeStream(cmd.ThreadId, e => sequences.Contains(e.Sequence)),
            ct);
    }
}
