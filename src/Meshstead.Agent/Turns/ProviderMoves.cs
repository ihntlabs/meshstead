using Meshstead.Agents;
using Meshstead.Rooms;

namespace Meshstead.Turns;

/// <summary>How a turn's step moves to the next entry of its agent's chain when the entry it ran on failed in a way that moves it.</summary>
public static class ProviderMoves
{
    /// <summary>
    /// One write, only while <paramref name="live"/> (the caller's step precondition) holds and the turn's record still holds entry
    /// <paramref name="heldEntry"/> (<see cref="TurnRecord.ProviderEntry"/>, as the caller read it): it appends <see cref="TurnProviderSwitched"/>
    /// to entry <paramref name="fromEntry"/> + 1, leaving <paramref name="from"/> for <paramref name="why"/>, and publishes the step again
    /// (<see cref="DecideNext"/>, attempt 0, <paramref name="compacted"/> kept) in the same commit, so the switch and the step it sends are saved
    /// together. The two entries differ only when an edit made the chain shorter than the record's entry, which then runs from the top.
    /// Returns false, having written nothing, when the guard fails: the turn was closed first, or another delivery of the step moved it
    /// already. The caller then tells the chat to drop what the failed call streamed (<see cref="ITurnNotifier.StepRetrying"/>), as a retry does.
    /// </summary>
    public static Task<bool> MoveAsync(TurnWriter writer, Guid threadId, Guid turnId, int step, bool compacted, int fromEntry, int heldEntry,
        ProviderChoice from, FallbackReason why, DateTimeOffset now, Func<TurnRecord?, bool> live, CancellationToken ct, bool heldEscalated = false) =>
        MoveToAsync(writer, threadId, turnId, step, compacted, fromEntry + 1, heldEntry, from, why, now, live, ct, escalated: false, heldEscalated: heldEscalated);

    /// <summary>
    /// Returns true when the turn record still matches the optimistic provider state (<paramref name="heldEntry"/> and <paramref name="heldEscalated"/>)
    /// that the step decision was computed from.
    /// </summary>
    public static bool MatchesHeld(TurnRecord? record, int heldEntry, bool heldEscalated) =>
        record is not null && record.ProviderEntry == heldEntry && record.Escalated == heldEscalated;

    /// <summary>
    /// Moves the turn's step to <paramref name="toEntry"/> under the same optimistic guard on (<paramref name="heldEntry"/>, <paramref name="heldEscalated"/>).
    /// </summary>
    public static Task<bool> MoveToAsync(TurnWriter writer, Guid threadId, Guid turnId, int step, bool compacted, int toEntry, int heldEntry,
        ProviderChoice from, FallbackReason why, DateTimeOffset now, Func<TurnRecord?, bool> live, CancellationToken ct, bool escalated = false, bool heldEscalated = false) =>
        writer.WriteAsync(threadId, turnId, r => live(r) && MatchesHeld(r, heldEntry, heldEscalated), async w =>
        {
            w.Stream.AppendOne(new TurnProviderSwitched(turnId, step, toEntry, from.Provider, from.Model, why, now, Escalated: escalated));
            await w.Outbox.PublishAsync(new DecideNext(threadId, turnId, step, 0, compacted));
        }, ct);
}
