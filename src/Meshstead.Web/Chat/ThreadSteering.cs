using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Wolverine;

namespace Meshstead.Web.Chat;

public enum SteerTurnOutcome { Ok, ThreadNotFound, TurnNotRunning }

/// <summary>
/// Shared mid-turn steering logic: locks the thread stream, verifies the turn is still running
/// and not stopped, appends <see cref="TurnSteered"/>, and cascades <see cref="BroadcastTurnSteered"/>.
/// </summary>
public static class ThreadSteering
{
    public static async Task<(SteerTurnOutcome Outcome, DateTimeOffset At, OutgoingMessages Cascade)> SteerTurnAsync(
        IDocumentSession session,
        Guid threadId,
        Guid roomId,
        Guid turnId,
        Person actor,
        string text,
        TimeProvider clock,
        CancellationToken ct)
    {
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        if (stream.Aggregate is not { Closed: false } thread)
            return (SteerTurnOutcome.ThreadNotFound, default, []);

        var turn = await session.LoadAsync<TurnRecord>(turnId, ct);
        if (turn is not { Status: TurnStatus.Started or TurnStatus.AwaitingApproval }
            || turn.ThreadId != threadId
            || thread.StoppedTurns.Contains(turnId))
        {
            return (SteerTurnOutcome.TurnNotRunning, default, []);
        }

        var at = clock.GetUtcNow();
        stream.AppendOne(new TurnSteered(turnId, actor.Id, text, at));
        var cascade = new OutgoingMessages
        {
            new BroadcastTurnSteered(threadId, roomId, turnId, actor.Id, actor.DisplayName, text, at, turn.Audience),
        };
        return (SteerTurnOutcome.Ok, at, cascade);
    }
}
