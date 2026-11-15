using Marten;
using JasperFx.Events;
using Meshstead.Rooms;
using Meshstead.Messages;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Marten;

namespace Meshstead.Turns;

/// <summary>
/// What a turn write sees: the thread stream, locked; the turn's record, current under that lock (null when
/// the turn has no events yet, as at its claim, and always null for a thread write, <see cref="TurnWriter.WriteThreadAsync"/>);
/// and an outbox whose messages commit with the events.
/// </summary>
public sealed record TurnWrite(IEventStream<ConversationThread> Stream, TurnRecord? Record, IMartenOutbox Outbox);

/// <summary>
/// The one way a turn writes to its thread. Every attempt opens a fresh session enrolled in a fresh outbox,
/// takes the thread stream's exclusive lock (which every writer of a thread takes), and reads the turn's
/// record. Only when the guard passes on that record does it run the write and commit the events and the
/// outbox's messages in one transaction, so a turn's next step is sent exactly when its state is saved.
/// A write for the thread as a whole (<see cref="WriteThreadAsync"/>) reads no record and asks no guard; the rest is the same.
/// A lost lock race, or a database blip, is retried with <see cref="TurnSettings.CommitDelays"/> (<see cref="CommitRetry"/>):
/// a session whose lock attempt failed is unusable, which is why nothing is reused between attempts.
/// <para>
/// Every write also hands the thread on. When the events a write appends free the thread (the holder's
/// <c>TurnCompleted</c>, <c>TurnFailed</c>, <c>TurnPassed</c>, <c>TurnSkipped</c> or <c>TurnParked</c>, an
/// interrupted close included) or end the first waiting turn while the thread is free, and nothing in the
/// same write takes the thread, the first turn still waiting gets its <see cref="RunTurn"/> (or, for a parked turn
/// waiting to carry on, its <see cref="ResumeTurn"/>) in the same outbox: one only, since the next is handed on when that one ends. It lives here, in the one write path,
/// so no way of ending a turn can forget it. For the same reason a turn that ends here gets its
/// <see cref="SettleCheckpoint"/>, in the same outbox. A handed-on <see cref="RunTurn"/> may meet its own backstop
/// retry or a redelivery; that is harmless, because the claim is idempotent per turn: a turn already started
/// or finished claims to <c>RetryAfter</c> its lease or to <c>Done</c>, and never starts twice.
/// </para>
/// </summary>
public sealed class TurnWriter(IDocumentStore store, IServiceScopeFactory scopes, TurnSettings settings, TimeProvider clock)
{
    /// <summary>
    /// Writes under the thread lock when <paramref name="guard"/> passes. Returns false, having written
    /// nothing, when it does not, and always when the thread is missing or closed (the guard is not asked).
    /// <paramref name="write"/> may run more than once (once per attempt); it must only append and publish through the
    /// <see cref="TurnWrite"/> it is given.
    /// </summary>
    public Task<bool> WriteAsync(Guid threadId, Guid turnId, Func<TurnRecord?, bool> guard, Func<TurnWrite, ValueTask> write, CancellationToken ct) =>
        WriteUnderLockAsync(threadId, (turnId, guard), write, ct);

    /// <summary>
    /// Writes for the thread as a whole, under the same lock and with the same hand-on as <see cref="WriteAsync"/>, but for no
    /// one turn: no turn's record is read and no guard is asked (<see cref="TurnWrite.Record"/> is null). Returns false, having
    /// written nothing, when the thread is missing or closed. <paramref name="write"/> may run more than once (once per attempt);
    /// it must only append and publish through the <see cref="TurnWrite"/> it is given.
    /// </summary>
    public Task<bool> WriteThreadAsync(Guid threadId, Func<TurnWrite, ValueTask> write, CancellationToken ct) =>
        WriteUnderLockAsync(threadId, null, write, ct);

    /// <summary>
    /// The one body of both writes: the closed-thread check and the hand-on live here once. <paramref name="turn"/> is the turn
    /// whose record is read under the lock and given to its guard, or null for a thread write.
    /// </summary>
    private async Task<bool> WriteUnderLockAsync(Guid threadId, (Guid Id, Func<TurnRecord?, bool> Guard)? turn, Func<TurnWrite, ValueTask> write, CancellationToken ct)
    {
        var wrote = false;
        await CommitRetry.RunAsync(async () =>
        {
            wrote = false;
            await using var scope = scopes.CreateAsyncScope();
            var outbox = scope.ServiceProvider.GetRequiredService<IMartenOutbox>();
            await using var session = store.LightweightSession();
            outbox.Enroll(session);

            var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
            // A thread that does not exist or is closed (deleted) is written by nothing. The first check is what keeps an
            // append to a deleted thread's id from starting a stream there again; the second is what a late result, a
            // queued turn or a queued tool call meets when its chat is gone.
            if (stream.Aggregate is not { Closed: false }) return;
            TurnRecord? record = null;
            if (turn is { } t)
            {
                record = await session.LoadAsync<TurnRecord>(t.Id, ct);
                if (!t.Guard(record)) return;
            }

            var before = stream.Aggregate;
            await write(new TurnWrite(stream, record, outbox));
            // A turn that ended may have changed its workspace: its files are measured once it is over.
            foreach (var ended in Settled(stream.Events.Select(e => e.Data).OfType<ITurnEvent>().ToList()))
                await outbox.PublishAsync(new SettleCheckpoint(threadId, ended));
            if (NextInLine(before, stream.Events.Select(e => e.Data).OfType<ITurnEvent>().ToList()) is { } next)
            {
                if (next.Resume) await outbox.PublishAsync(new ResumeTurn(threadId, next.TurnId));
                else await outbox.PublishAsync(new RunTurn(threadId, next.TriggerMessageId, next.Agent, next.Mode, next.NamedPlainly));
            }
            await session.SaveChangesAsync(ct);
            wrote = true;
        }, settings.CommitDelays, clock, ct);
        return wrote;
    }

    /// <summary>
    /// The turns these events end having run (completed, failed or passed), each once: whatever they did to a workspace is
    /// done. A passed turn may have run tools (a listener that worked and then stayed quiet, or one sent away between steps);
    /// settling one that changed nothing is a no-op. A skipped turn never ran.
    /// </summary>
    internal static IReadOnlyList<Guid> Settled(IReadOnlyList<ITurnEvent> appended) =>
        appended.Where(e => e is TurnCompleted or TurnFailed or TurnPassed).Select(e => e.TurnId).Distinct().ToList();

    /// <summary>
    /// The waiting turn to hand the thread to after <paramref name="appended"/>, or null. Decided from the
    /// events this write appends, against the thread as it was before them: the inline snapshot has not
    /// seen them yet.
    /// </summary>
    internal static QueuedTurn? NextInLine(ConversationThread? before, IReadOnlyList<ITurnEvent> appended)
    {
        if (before is null || before.Waiting.Count == 0) return null;
        // This write takes the thread itself (a claim starting or resuming a turn): nothing to hand on.
        if (appended.Any(e => e is TurnStarted or TurnResumed)) return null;

        var ended = appended.Where(e => e is TurnCompleted or TurnFailed or TurnPassed or TurnSkipped).Select(e => e.TurnId).ToHashSet();
        var freed = before.ActiveTurn is { } active
            ? appended.Any(e => e.TurnId == active && e is TurnCompleted or TurnFailed or TurnPassed or TurnSkipped or TurnParked)
            // The thread was already free and the turn it was handed to ended without starting (skipped):
            // the next in line must not wait for its backstop.
            : ended.Contains(before.Waiting[0].TurnId);
        if (!freed) return null;

        return before.Waiting.FirstOrDefault(q => !ended.Contains(q.TurnId));
    }
}
