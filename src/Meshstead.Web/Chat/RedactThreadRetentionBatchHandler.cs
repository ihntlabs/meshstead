using JasperFx;
using Marten;
using Marten.Events;
using Marten.Events.Archiving;
using Marten.Exceptions;
using Meshstead.Messages;
using Meshstead.Rooms;
using Npgsql;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Chat;

public sealed record RetentionBatchPlan(
    IReadOnlySet<long> SequencesToMask,
    IReadOnlyList<TurnRecord> TurnsToScrub);

/// <summary>
/// Masks expired message, turn, tool, steering, approval, checklist, compaction, and continuation payloads in Marten's
/// <c>mt_events</c> table for one bounded Mode B retention batch, and guarantees expired <see cref="TurnRecord"/> rows
/// remain scrubbed even when <c>TurnChecklistUpdated</c> re-runs inline projection during the sweep commit.
/// Idempotent: re-running skips already-masked events and already-scrubbed turns.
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

    public static async Task<RetentionBatchPlan> LoadAsync(
        RedactThreadRetentionBatch cmd,
        IQuerySession query,
        CancellationToken ct)
    {
        if (cmd.MessageIds.Count == 0 && cmd.TurnIds.Count == 0 && cmd.SummaryIds.Count == 0)
            return new RetentionBatchPlan(new HashSet<long>(), []);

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

        var sequences = MessageRedaction.PlanRetentionBatch(
            events,
            cmd.MessageIds.ToHashSet(),
            cmd.TurnIds.ToHashSet(),
            cmd.SummaryIds.ToHashSet());

        IReadOnlyList<TurnRecord> turnsToScrub = [];
        if (cmd.TurnIds.Count > 0)
        {
            var turns = await query.LoadManyAsync<TurnRecord>(ct, cmd.TurnIds.Distinct().ToArray());
            turnsToScrub =
            [
                .. turns.Where(t =>
                    t.ThreadId == cmd.ThreadId
                    && (t.SteeringNotes.Count > 0
                        || t.LastAdvisorGuidance is not null
                        || t.Checklist.Count > 0
                        || t.PassReason is not null
                        || t.OpenCalls.Count > 0
                        || t.Allowances.Count > 0)),
            ];
        }

        return new RetentionBatchPlan(sequences, turnsToScrub);
    }

    // Idiom deviation: async HandleAsync because Marten's IDocumentStore.Advanced.ApplyEventDataMasking opens and commits its own
    // LightweightSession before Wolverine commits any returned IMartenOp. Safe on retry: masking is monotonic/idempotent, sequence
    // numbers never change, PlanRetentionBatch skips already-masked events, and TurnRecord scrubbing only clears expired fields.
    // All blob deletions are already queued in SweepRoomChatRetentionHandler before this message executes.
    public static async Task<List<IMartenOp>> HandleAsync(
        RedactThreadRetentionBatch cmd,
        RetentionBatchPlan plan,
        IDocumentStore store,
        CancellationToken ct)
    {
        if (plan.SequencesToMask.Count > 0)
        {
            await store.Advanced.ApplyEventDataMasking(
                m => m.IncludeStream(cmd.ThreadId, e => plan.SequencesToMask.Contains(e.Sequence)),
                ct);
        }

        if (plan.TurnsToScrub.Count == 0)
            return [];

        var ops = new List<IMartenOp>(plan.TurnsToScrub.Count);
        foreach (var turn in plan.TurnsToScrub)
        {
            turn.SteeringNotes.Clear();
            turn.LastAdvisorGuidance = null;
            turn.Checklist.Clear();
            turn.PassReason = null;
            turn.OpenCalls.Clear();
            turn.Allowances = [];
            ops.Add(MartenOps.Store(turn));
        }
        return ops;
    }
}
