using Marten;
using Microsoft.Extensions.Logging;
using Meshstead.Agents;
using Meshstead.Rooms;
using Wolverine;

namespace Meshstead.Turns;

/// <summary>
/// The turn watchdog. A turn that is still running when its lease has run out (<see cref="TurnLease"/>: counted from
/// its last activity, or to the end of the calls it is running, whichever is later) lost its runner (a step that never
/// came back, a call that hung, a node that died): it is closed as interrupted and announced, as a claim would. A
/// running turn inside its lease is looked at again when the lease would end; a finished or parked turn is left alone,
/// and the watch stops.
/// </summary>
public static class CheckTurnHandler
{
    public static async Task Handle(
        CheckTurn cmd,
        IDocumentStore store,
        ITurnNotifier notifier,
        TurnWriter writer,
        TurnSettings settings,
        TimeProvider clock,
        ILogger<CheckTurn> logger,
        CancellationToken ct)
    {
        var closed = false;
        TurnRecord? record = null;
        await writer.WriteAsync(cmd.ThreadId, cmd.TurnId, r => r?.Status == TurnStatus.Started, async w =>
        {
            closed = false;
            record = w.Record!;
            var lease = await w.Outbox.Session!.LoadAsync<TurnLeaseRecord>(cmd.TurnId, ct);
            // No time at all means the turn started before turns had a lease: it is long gone.
            if (TurnLease.End(record, settings, lease) is { } end && end > clock.GetUtcNow())
            {
                await w.Outbox.ScheduleAsync(cmd, end);
                return;
            }

            logger.LogWarning("Turn {TurnId} did nothing for a whole lease; marking it interrupted.", cmd.TurnId);
            w.Stream.AppendOne(new TurnFailed(cmd.TurnId, "interrupted"));
            closed = true;
        }, ct);

        if (!closed || record is null) return;
        await AnnounceAsync(store, notifier, record, logger, ct);
    }

    private static async Task AnnounceAsync(IDocumentStore store, ITurnNotifier notifier,
        TurnRecord record, ILogger logger, CancellationToken ct)
    {
        Dictionary<string, string> agentNames;
        await using (var q = store.QuerySession())
        {
            var thread = await q.LoadAsync<ConversationThread>(record.ThreadId, ct);
            agentNames = thread is null ? [] : (await q.Query<AgentDefinition>().Where(a => a.OrgId == thread.OrgId).ToListAsync(ct))
                .ToDictionary(a => a.Id, a => a.DisplayName);
        }
        // Announced in the turn's own context: where it was, and who it was for (its pinned audience still in the room). The
        // failure goes to them alone, as every turn-scoped send does.
        await TurnNotices.InterruptedAsync(store, notifier, logger, [new InterruptedTurn(record.Id, record.Agent)], agentNames, ct);
    }
}
