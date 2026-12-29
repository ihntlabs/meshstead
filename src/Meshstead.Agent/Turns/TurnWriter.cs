using Marten;
using Marten.Patching;
using JasperFx.Events;
using Meshstead.Delivery;
using Meshstead.Jobs;
using Meshstead.Memories;
using Meshstead.Rooms;
using Meshstead.Messages;
using Meshstead.Skills;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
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
/// <see cref="SettleCheckpoint"/>, and one no job set going its <see cref="ReviewSkills"/> for later, in the same outbox. A handed-on <see cref="RunTurn"/> may meet its own backstop
/// retry or a redelivery; that is harmless, because the claim is idempotent per turn: a turn already started
/// or finished claims to <c>RetryAfter</c> its lease or to <c>Done</c>, and never starts twice.
/// </para>
/// </summary>
public sealed class TurnWriter(IDocumentStore store, IServiceScopeFactory scopes, TurnSettings settings, SkillReviewSettings reviews, MemoryLearningSettings learning, TimeProvider clock)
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
            var settled = Settled(stream.Events.Select(e => e.Data).OfType<ITurnEvent>().ToList());
            foreach (var ended in settled)
            {
                await outbox.PublishAsync(new SettleCheckpoint(threadId, ended));
                session.Delete<TurnLeaseRecord>(ended);
                // Ephemeral reasoning is only replayed on later steps of the same turn (PromptBuilder.AddStep).
                // Clear it from TurnStepRecord once the turn settles so thinking/encrypted blobs are not kept indefinitely.
                session.Patch<TurnStepRecord>(s => s.ThreadId == threadId && s.TurnId == ended)
                    .Delete(s => s.Reasoning!)
                    .Delete(s => s.ReasoningItems!)
                    .Delete(s => s.ReasoningSource!);
            }
            var records = await SettledRecordsAsync(session, record, settled, ct);
            // A job's turn that ended tells its job, in the same commit, so the run's end is never lost between the two.
            foreach (var ended in JobRunsEnded(records, stream.Events.Select(e => e.Data).ToList(), settled))
                await outbox.PublishAsync(ended);
            // A board card's turn that ended or parked tells its CardWorkflowSaga in the same commit.
            var appendedData = stream.Events.Select(e => e.Data).ToList();
            foreach (var ended in CardRunsEnded(records, appendedData, settled))
                await outbox.PublishAsync(ended);
            if (record is not null && Initiators.BoardCardOf(record.InitiatedBy) is { } parkedCardId)
            {
                foreach (var parked in appendedData.OfType<TurnParked>())
                    await outbox.PublishAsync(new CardTurnParked(parkedCardId, parked.TurnId));
                foreach (var resumed in appendedData.OfType<TurnResumed>())
                    await outbox.PublishAsync(new CardTurnResumed(parkedCardId, resumed.TurnId));
            }
            var skippedTurns = appendedData.OfType<TurnSkipped>().Select(s => s.TurnId).Distinct().ToList();
            if (skippedTurns.Count > 0)
            {
                var skippedRecords = await SettledRecordsAsync(session, record, skippedTurns, ct);
                foreach (var skippedTurnId in skippedTurns)
                {
                    if (skippedRecords.TryGetValue(skippedTurnId, out var skippedRec)
                        && Initiators.BoardCardOf(skippedRec.InitiatedBy) is { } skippedCardId)
                    {
                        await outbox.PublishAsync(new CardTurnEnded(skippedCardId, skippedTurnId, JobEndings.Failed));
                    }
                }
            }
            // Every agent reply posted here cascades a durable delivery request in the same commit.
            foreach (var delivery in ReplyDeliveries(records, stream.Events.Select(e => e.Data).ToList()))
                await outbox.PublishAsync(delivery);
            // Any other's conversation is looked back over once it has been quiet; whether there is anything to do is decided then.
            foreach (var ended in Reviewed(records, settled))
            {
                await outbox.ScheduleAsync(new ReviewSkills(threadId, ended), clock.GetUtcNow() + reviews.Quiet);
                await outbox.ScheduleAsync(new LearnFromChat(threadId, ended), clock.GetUtcNow() + learning.Quiet);
            }
            if (NextInLine(before, stream.Events.Select(e => e.Data).OfType<ITurnEvent>().ToList()) is { } next)
            {
                if (next.Resume) await outbox.PublishAsync(new ResumeTurn(threadId, next.TurnId));
                else await outbox.PublishAsync(HandOffRunTurn(threadId, next));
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
    /// A <see cref="JobRunEnded"/> for each of <paramref name="settled"/> that a job set going: its stored
    /// <see cref="TurnRecord.InitiatedBy"/> names the job (<see cref="Initiators.JobOf"/>, the id the end is addressed to; a malformed
    /// job initiator names no job to tell, and only a run's own turn is ever acted on). How the
    /// turn ended is read from the event this write appended for it: <see cref="TurnCompleted"/> posted its reply (the appended
    /// <see cref="MessagePosted"/> of that turn is the run's message), <see cref="TurnPassed"/> is a job's <c>[SILENT]</c> (a job's
    /// turn is a named one, and a named turn passes otherwise only when a person stopped it, which counts as failed: <see cref="JobEndings.ForPass"/>), and <see cref="TurnFailed"/> failed.
    /// </summary>
    private static IReadOnlyList<JobRunEnded> JobRunsEnded(IReadOnlyDictionary<Guid, TurnRecord> records, IReadOnlyList<object> appended,
        IReadOnlyList<Guid> settled)
    {
        var ends = new List<JobRunEnded>();
        foreach (var turn in settled)
        {
            if (!records.TryGetValue(turn, out var r) || Initiators.JobOf(r.InitiatedBy) is not { } job) continue;
            var ending = appended.OfType<ITurnEvent>().Last(e => e.TurnId == turn && e is TurnCompleted or TurnFailed or TurnPassed) switch
            {
                TurnCompleted => JobEndings.Completed,
                TurnPassed p => JobEndings.ForPass(p.Reason),
                _ => JobEndings.Failed,
            };
            var reply = appended.OfType<MessagePosted>().LastOrDefault(m => m.TurnId == turn && m.AuthorKind == AuthorKind.Agent);
            ends.Add(new JobRunEnded(job, turn, ending, ending == JobEndings.Completed ? reply?.MessageId : null));
        }
        return ends;
    }

    private static IReadOnlyList<CardTurnEnded> CardRunsEnded(IReadOnlyDictionary<Guid, TurnRecord> records, IReadOnlyList<object> appended,
        IReadOnlyList<Guid> settled)
    {
        var ends = new List<CardTurnEnded>();
        foreach (var turn in settled)
        {
            if (!records.TryGetValue(turn, out var r) || Initiators.BoardCardOf(r.InitiatedBy) is not { } cardId) continue;
            var ending = appended.OfType<ITurnEvent>().Last(e => e.TurnId == turn && e is TurnCompleted or TurnFailed or TurnPassed) switch
            {
                TurnCompleted => JobEndings.Completed,
                TurnPassed p => JobEndings.ForPass(p.Reason),
                _ => JobEndings.Failed,
            };
            var reply = appended.OfType<MessagePosted>().LastOrDefault(m => m.TurnId == turn && m.AuthorKind == AuthorKind.Agent);
            ends.Add(new CardTurnEnded(cardId, turn, ending, ending == JobEndings.Completed ? reply?.MessageId : null));
        }
        return ends;
    }

    /// <summary>The settled turns a review follows: those with a record that no job set going (a job saves no skill, nor does a review of its turn).</summary>
    internal static IReadOnlyList<Guid> Reviewed(IReadOnlyDictionary<Guid, TurnRecord> records, IReadOnlyList<Guid> settled) =>
        [.. settled.Where(t => records.TryGetValue(t, out var r) && !Initiators.ByJob(r.InitiatedBy))];

    /// <summary>
    /// Durable delivery requests for every agent reply appended in this write: a job's turn makes a <see cref="DeliveryKind.JobPost"/>
    /// (carrying its job id); a person's turn makes an <see cref="DeliveryKind.AgentReply"/> for that turn's speaker.
    /// Silent/stopped/sent-away turns append <see cref="TurnPassed"/> and never post a message, so none is emitted.
    /// </summary>
    private static IReadOnlyList<RequestDelivery> ReplyDeliveries(IReadOnlyDictionary<Guid, TurnRecord> records, IReadOnlyList<object> appended)
    {
        var requests = new List<RequestDelivery>();
        foreach (var msg in appended.OfType<MessagePosted>())
        {
            if (msg.AuthorKind != AuthorKind.Agent || msg.TurnId is not { } turnId) continue;
            if (!records.TryGetValue(turnId, out var turn)) continue;
            var jobId = Initiators.JobOf(turn.InitiatedBy);
            var kind = jobId is not null ? DeliveryKind.JobPost : DeliveryKind.AgentReply;
            requests.Add(new RequestDelivery(
                msg.OrgId,
                turn.Speaker,
                msg.RoomId,
                msg.ThreadId,
                $"msg:{msg.MessageId:N}",
                kind,
                MessageId: msg.MessageId,
                TurnId: turnId,
                JobId: jobId));
        }
        return requests;
    }

    /// <summary>
    /// The records of the turns this write ends: <paramref name="guarded"/>, the one it read under the lock, and one batched read for any
    /// other (an interrupted turn closed by another's claim).
    /// </summary>
    private static async Task<IReadOnlyDictionary<Guid, TurnRecord>> SettledRecordsAsync(IDocumentSession session, TurnRecord? guarded,
        IReadOnlyList<Guid> settled, CancellationToken ct)
    {
        var records = new Dictionary<Guid, TurnRecord>();
        if (guarded is not null && settled.Contains(guarded.Id)) records[guarded.Id] = guarded;
        var others = settled.Where(t => !records.ContainsKey(t)).ToList();
        if (others.Count > 0)
            foreach (var r in await session.LoadManyAsync<TurnRecord>(ct, others))
                records[r.Id] = r;
        return records;
    }

    internal static RunTurn HandOffRunTurn(Guid threadId, QueuedTurn next) =>
        new(threadId, next.TriggerMessageId, next.Agent, next.Mode, next.NamedPlainly, next.WaitForAgentIdle, next.TurnId, next.ReasoningEffort, next.ForceEscalate);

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

        var parkedByTurn = new Dictionary<Guid, string>(before.ParkedTurns);
        foreach (var approval in before.PendingApprovals.Values)
            parkedByTurn.TryAdd(approval.TurnId, approval.Agent);
        foreach (var waiting in before.Waiting)
            if (waiting.Resume)
                parkedByTurn.TryAdd(waiting.TurnId, waiting.Agent);
        foreach (var approval in appended.OfType<ApprovalRequested>())
            parkedByTurn.TryAdd(approval.TurnId, approval.Agent);
        foreach (var parked in appended.OfType<TurnParked>())
        {
            if (before.ActiveTurn == parked.TurnId && !string.IsNullOrEmpty(before.ActiveAgent))
                parkedByTurn[parked.TurnId] = before.ActiveAgent;
        }
        foreach (var endedId in ended)
            parkedByTurn.Remove(endedId);
        var parkedAgents = parkedByTurn.Values.ToHashSet(StringComparer.Ordinal);

        var unblockedWaiting = before.ActiveTurn is null
            && before.Waiting.Any(q =>
                !ended.Contains(q.TurnId)
                && q.WaitForAgentIdle
                && !q.Resume
                && before.HasParkedTurnForAgent(q.Agent)
                && !parkedAgents.Contains(q.Agent));

        var freed = before.ActiveTurn is { } active
            ? appended.Any(e => e.TurnId == active && e is TurnCompleted or TurnFailed or TurnPassed or TurnSkipped or TurnParked)
            // The thread was already free and either the first eligible waiting turn ended without starting (skipped),
            // or a parked turn ended and unblocked a WaitForAgentIdle turn behind it.
            : (before.Waiting.FirstOrDefault(q => q.Resume || !q.WaitForAgentIdle || !before.HasParkedTurnForAgent(q.Agent)) is { } head
                && ended.Contains(head.TurnId))
              || unblockedWaiting;
        if (!freed) return null;

        var remaining = before.Waiting
            .Where(q => !ended.Contains(q.TurnId) && (q.Resume || !q.WaitForAgentIdle || !parkedAgents.Contains(q.Agent)))
            .ToList();
        return remaining.FirstOrDefault(q => q.Resume) ?? remaining.FirstOrDefault();
    }
}
