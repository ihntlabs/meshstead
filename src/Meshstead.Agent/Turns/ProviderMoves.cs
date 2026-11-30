using Meshstead.Agents;
using Meshstead.Rooms;

namespace Meshstead.Turns;

/// <summary>How a turn's step moves to the next entry of its agent's chain when the entry it ran on failed in a way that moves it.</summary>
public static class ProviderMoves
{
    /// <summary>
    /// One write under <paramref name="live"/>, the caller's whole guard (its step's precondition and the entry the turn's record must still
    /// hold): it appends <see cref="TurnProviderSwitched"/> to entry <paramref name="fromEntry"/> + 1, leaving <paramref name="from"/> for
    /// <paramref name="why"/>, and publishes the step again (<see cref="DecideNext"/>, attempt 0, <paramref name="compacted"/> kept) in the same
    /// commit, so the switch and the step it sends are saved together. Returns false, having written nothing, when the guard fails: the turn
    /// was closed first, or another delivery of the step moved it already. The caller then tells the chat to drop what the failed call
    /// streamed (<see cref="ITurnNotifier.StepRetrying"/>), as a retry does.
    /// </summary>
    public static Task<bool> MoveAsync(TurnWriter writer, Guid threadId, Guid turnId, int step, bool compacted, int fromEntry, ProviderChoice from,
        FallbackReason why, DateTimeOffset now, Func<TurnRecord?, bool> live, CancellationToken ct) =>
        writer.WriteAsync(threadId, turnId, live, async w =>
        {
            w.Stream.AppendOne(new TurnProviderSwitched(turnId, step, fromEntry + 1, from.Provider, from.Model, why, now));
            await w.Outbox.PublishAsync(new DecideNext(threadId, turnId, step, 0, compacted));
        }, ct);
}
