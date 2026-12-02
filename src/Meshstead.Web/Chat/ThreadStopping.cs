using Marten;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine;

namespace Meshstead.Web.Chat;

/// <summary>
/// Shared turn-cancellation logic used by both the Web API (<see cref="StopTurnEndpoint"/>)
/// and inbound channel <c>/stop</c> commands.
/// </summary>
public static class ThreadStopping
{
    public static async Task<(bool ThreadFound, int StoppedCount, OutgoingMessages Cascade)> StopTurnAsync(
        IDocumentSession session,
        Guid threadId,
        Guid turnId,
        Guid actorPersonId,
        TimeProvider clock,
        CancellationToken ct)
    {
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        if (stream.Aggregate is not { Closed: false } thread)
            return (false, 0, []);

        var turn = await session.LoadAsync<TurnRecord>(turnId, ct);
        if (turn is not { Status: TurnStatus.Started or TurnStatus.AwaitingApproval }
            || turn.ThreadId != threadId
            || thread.StoppedTurns.Contains(turnId))
        {
            return (true, 0, []);
        }

        stream.AppendOne(new TurnStopRequested(turnId, actorPersonId, clock.GetUtcNow()));
        var cascade = new OutgoingMessages();
        foreach (var pending in thread.PendingApprovals.Values.Where(p => p.TurnId == turnId))
            cascade.Add(new ExpireApproval(threadId, turnId, pending.CallId, Approvals.StoppedReason));

        return (true, 1, cascade);
    }

    public static async Task<(bool ThreadFound, int StoppedCount, OutgoingMessages Cascade)> StopAllRunningAsync(
        IDocumentSession session,
        Guid threadId,
        Guid actorPersonId,
        TimeProvider clock,
        CancellationToken ct)
    {
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        if (stream.Aggregate is not { Closed: false } thread)
            return (false, 0, []);

        var running = await session.Query<TurnRecord>()
            .Where(t => t.ThreadId == threadId && (t.Status == TurnStatus.Started || t.Status == TurnStatus.AwaitingApproval))
            .ToListAsync(ct);

        var now = clock.GetUtcNow();
        var cascade = new OutgoingMessages();
        var stopped = 0;

        foreach (var turn in running)
        {
            if (thread.StoppedTurns.Contains(turn.Id))
                continue;

            stream.AppendOne(new TurnStopRequested(turn.Id, actorPersonId, now));
            foreach (var pending in thread.PendingApprovals.Values.Where(p => p.TurnId == turn.Id))
                cascade.Add(new ExpireApproval(threadId, turn.Id, pending.CallId, Approvals.StoppedReason));
            stopped++;
        }

        return (true, stopped, cascade);
    }
}
