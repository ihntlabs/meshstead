using JasperFx;
using Marten;
using Meshstead.Rooms;

namespace Meshstead.Turns;

/// <summary>
/// When a turn's lease ends. Every place that judges whether a running turn has lost its runner asks this, and
/// nothing else: the claim (<see cref="ThreadClaim"/>), the watchdog (<see cref="CheckTurnHandler"/>), and the
/// running-turns view.
/// </summary>
public static class TurnLease
{
    /// <summary>
    /// The later of <see cref="TurnSettings.Lease"/> from the turn's last activity (across <paramref name="record"/>
    /// and any in-place <paramref name="lease"/> heartbeat, or its start) and the end of the calls it is running
    /// (<see cref="TurnRecord.CallsEndBy"/>), so a long call or active external heartbeat keeps its turn alive.
    /// Per-call deadlines stay on-stream (<see cref="ToolCallLeaseExtended"/>) so call completion clears them cleanly.
    /// Null when the record has no time at all: a turn that started before turns had a lease.
    /// </summary>
    public static DateTimeOffset? End(TurnRecord? record, TurnSettings settings, TurnLeaseRecord? lease = null)
    {
        if (record is null) return null;
        var lastActivity = Later(record.LastActivityAt, lease?.LastActivityAt) ?? record.StartedAt;
        var end = lastActivity + TurnSettings.Lease(settings.Timeout);
        if (record.CallsEndBy is { } calls)
            end = end is { } current && current > calls ? current : calls;
        foreach (var open in record.OpenCalls)
        {
            if (open is { AwaitingApproval: true, ExpiresAt: { } expiresAt })
            {
                var approvalEnd = expiresAt + TurnSettings.CallMargin;
                end = end is { } current && current > approvalEnd ? current : approvalEnd;
            }
        }
        return end;
    }

    /// <summary>
    /// Updates the running turn's <see cref="TurnLeaseRecord"/> in place without acquiring the thread stream lock
    /// or appending events to <c>mt_events</c>. Returns <c>false</c> without writing if the turn is no longer
    /// <see cref="TurnStatus.Started"/> on <paramref name="threadId"/>.
    /// </summary>
    public static async Task<bool> HeartbeatAsync(
        IDocumentStore store,
        Guid threadId,
        Guid turnId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        const int maxAttempts = 2;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            await using var session = store.LightweightSession();
            var batch = session.CreateBatchQuery();
            var turnRead = batch.Load<TurnRecord>(turnId);
            var leaseRead = batch.Load<TurnLeaseRecord>(turnId);
            await batch.Execute(ct);

            var turn = await turnRead;
            if (turn is not { Status: TurnStatus.Started } || turn.ThreadId != threadId)
                return false;

            var existing = await leaseRead;
            if (existing is null)
            {
                session.Insert(new TurnLeaseRecord
                {
                    Id = turnId,
                    ThreadId = threadId,
                    LastActivityAt = now,
                    UpdatedAt = now,
                });
            }
            else
            {
                existing.ThreadId = threadId;
                existing.LastActivityAt = Later(existing.LastActivityAt, now);
                existing.UpdatedAt = now;
                session.Update(existing);
            }

            try
            {
                await session.SaveChangesAsync(ct);
                return true;
            }
            catch (Exception e) when (attempt < maxAttempts && (StoreRaces.IsLostRace(e) || e is DocumentAlreadyExistsException))
            {
            }
        }

        return false;
    }

    private static DateTimeOffset? Later(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null || a.Value >= b.Value ? a : b;
}
