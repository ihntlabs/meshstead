using Marten;
using Microsoft.Extensions.Logging;
using Meshstead.Rooms;

namespace Meshstead.Turns;

/// <summary>Why a turn claims its thread: to start (<see cref="RunTurn"/>) or to carry on after its approvals were answered.</summary>
public enum ClaimKind { Start, Resume }

/// <summary>
/// <see cref="Taken"/>: the claim's own events and messages were committed. <see cref="Done"/>: the turn
/// must not run (finished, skipped, or not in a state to resume). <see cref="RetryAfter"/>: not yet;
/// nothing was written, and the caller should come back after <see cref="ClaimResult.Delay"/>.
/// </summary>
public enum ClaimOutcome { Taken, Done, RetryAfter }

/// <summary>A turn closed as interrupted during a claim. Agent is null when no record says.</summary>
public sealed record InterruptedTurn(Guid TurnId, string? Agent);

/// <summary>What a claim decided, and any turns it closed on the way (the caller announces them).</summary>
public sealed record ClaimResult(ClaimOutcome Outcome, TimeSpan Delay, IReadOnlyList<InterruptedTurn> Interrupted);

/// <summary>
/// Claims a thread for a turn, or decides it must not run (yet). Everything is read and written through
/// <see cref="TurnWriter"/>, under the thread stream's exclusive lock, so no two claims for one thread
/// interleave, on this node or any other. Each outcome commits once. A turn that finds the thread held by
/// another, or free with another turn first in its waiting line, joins that line (<see cref="TurnWaiting"/>, once)
/// and is handed the thread by <see cref="TurnWriter"/> when its turn comes; its own scheduled retry is only a backstop. A parked turn resuming
/// behind a busy thread waits in the same line, marked as a resume.
/// A turn's lease runs from its last activity, or to the end of the calls it is running (<see cref="TurnLease"/>),
/// whichever is later. A turn parked on an approval is not holding the thread and is never closed as interrupted: it
/// is waiting on a person, not on a runner.
/// </summary>
public static class ThreadClaim
{
    /// <summary>The shortest backstop a waiting start or resume schedules.</summary>
    private static readonly TimeSpan MinimumBackstop = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Takes the thread for <paramref name="turnId"/>. On <see cref="ClaimOutcome.Taken"/>,
    /// <paramref name="onTaken"/> has appended the caller's own events and messages (for a start,
    /// <c>TurnStarted</c> and the first <see cref="DecideNext"/>) in the claim's transaction; the claim
    /// itself never writes <c>TurnStarted</c>. <paramref name="start"/> is the command for
    /// <see cref="ClaimKind.Start"/>, null for <see cref="ClaimKind.Resume"/>.
    /// </summary>
    public static async Task<ClaimResult> TakeAsync(TurnWriter writer, Guid threadId, Guid turnId, ClaimKind kind, RunTurn? start,
        Func<TurnWrite, ValueTask> onTaken, TurnSettings settings, TimeProvider clock, ILogger logger, CancellationToken ct)
    {
        if (kind == ClaimKind.Start && start is null) throw new ArgumentNullException(nameof(start), "A start claim needs its RunTurn.");

        ClaimResult result = null!;
        var wrote = await writer.WriteAsync(threadId, turnId, _ => true, async w =>
        {
            // Runs once per attempt: everything it decides is decided afresh under the lock.
            var now = clock.GetUtcNow();
            result = kind == ClaimKind.Start
                ? await StartAsync(w, turnId, start!, onTaken, settings, now, logger, ct)
                : await ResumeAsync(w, turnId, onTaken, settings, now, logger, ct);
        }, ct);
        // Nothing ran: the thread is missing or closed, so there is nothing to claim, now or later.
        if (!wrote)
        {
            logger.LogInformation("Turn {TurnId} found its thread {ThreadId} missing or closed; it will not run.", turnId, threadId);
            return Done;
        }
        return result;
    }

    private static readonly ClaimResult Done = new(ClaimOutcome.Done, TimeSpan.Zero, []);

    /// <summary>
    /// When the turn's lease runs out (<see cref="TurnLease.End"/>); null means it started before turns had a lease, so it
    /// is long gone.
    /// </summary>
    private static DateTimeOffset? LeaseEnd(TurnRecord? record, TurnSettings settings, TurnLeaseRecord? lease = null) =>
        TurnLease.End(record, settings, lease);

    private static bool Expired(TurnRecord? record, TurnSettings settings, DateTimeOffset now, TurnLeaseRecord? lease = null) =>
        LeaseEnd(record, settings, lease) is not { } end || now >= end;

    private static async Task<ClaimResult> StartAsync(TurnWrite w, Guid turn, RunTurn cmd, Func<TurnWrite, ValueTask> onTaken,
        TurnSettings settings, DateTimeOffset now, ILogger logger, CancellationToken ct)
    {
        var thread = w.Stream.Aggregate;
        var record = w.Record;
        // A turn started before TurnRecord existed has no record, but the thread still names it active.
        var status = record?.Status ?? (thread?.ActiveTurn == turn ? TurnStatus.Started : null);
        if (status is TurnStatus.Completed or TurnStatus.Failed or TurnStatus.Passed or TurnStatus.Skipped)
        {
            logger.LogInformation("Turn {TurnId} already finished; ignoring the repeat.", turn);
            return Done;
        }
        if (status == TurnStatus.AwaitingApproval)
        {
            // Parked on a person's answer: its resume, not a repeat RunTurn, carries it on.
            logger.LogInformation("Turn {TurnId} is waiting on an approval; ignoring the repeat.", turn);
            return Done;
        }
        if (status == TurnStatus.Started)
        {
            var selfLease = await w.Outbox.Session!.LoadAsync<TurnLeaseRecord>(turn, ct);
            if (!Expired(record, settings, now, selfLease))
            {
                // Started and maybe still running elsewhere: never close a turn under its runner.
                var wait = LeaseEnd(record, settings, selfLease)!.Value - now;
                logger.LogInformation("Turn {TurnId} is already running; looking again in {Wait}.", turn, wait);
                return new ClaimResult(ClaimOutcome.RetryAfter, wait, []);
            }

            // Started, never finished, and past its lease: the runner died. Close it; never answer twice.
            logger.LogWarning("Turn {TurnId} was interrupted; marking it failed.", turn);
            w.Stream.AppendOne(new TurnFailed(turn, "interrupted"));
            return new ClaimResult(ClaimOutcome.Done, TimeSpan.Zero, [new InterruptedTurn(turn, cmd.Agent)]);
        }

        var interrupted = new List<InterruptedTurn>();
        if (await HolderAsync(w, turn, settings, now, interrupted, logger, ct) is { } holder)
        {
            // Wait in line: the turn that frees the thread hands it to the first in line (TurnWriter).
            // The retry is a backstop for a hand-off that never comes; it is due when the holder's lease ends.
            if (thread?.Waiting.Any(q => q.TurnId == turn) != true)
                w.Stream.AppendOne(new TurnWaiting(turn, cmd.TriggerMessageId, cmd.Agent, cmd.Mode, cmd.NamedPlainly, now,
                    WaitForAgentIdle: cmd.WaitForAgentIdle, ReasoningEffort: cmd.ReasoningEffort, ForceEscalate: cmd.ForceEscalate));
            var backstop = LeaseEnd(holder.Record, settings, holder.Lease)!.Value - now;
            return new ClaimResult(ClaimOutcome.RetryAfter, backstop < MinimumBackstop ? MinimumBackstop : backstop, []);
        }

        if (cmd.WaitForAgentIdle && thread is not null && thread.HasParkedTurnForAgent(cmd.Agent))
        {
            logger.LogInformation("Turn {TurnId} waits: agent {Agent} has a parked turn on the thread.", turn, cmd.Agent);
            if (thread.Waiting.All(q => q.TurnId != turn))
                w.Stream.AppendOne(new TurnWaiting(turn, cmd.TriggerMessageId, cmd.Agent, cmd.Mode, cmd.NamedPlainly, now,
                    Resume: false, WaitForAgentIdle: true, ReasoningEffort: cmd.ReasoningEffort, ForceEscalate: cmd.ForceEscalate));
            return new ClaimResult(ClaimOutcome.RetryAfter, TurnSettings.Lease(settings.Timeout), interrupted);
        }

        // An optional turn only runs while the agent is still listening, and only for the newest
        // message queued for it (the debounce): a burst of messages is answered once.
        if (cmd.Mode == TurnMode.Optional && thread is not null)
        {
            var reason = !thread.Engaged.ContainsKey(cmd.Agent) ? "not-engaged"
                : thread.LastQueued.TryGetValue(cmd.Agent, out var newest) && newest != cmd.TriggerMessageId ? "superseded"
                : null;
            if (reason is not null)
            {
                w.Stream.AppendOne(new TurnSkipped(turn, cmd.Agent, cmd.TriggerMessageId, reason));
                return new ClaimResult(ClaimOutcome.Done, TimeSpan.Zero, interrupted);
            }
        }

        // A free thread with turns waiting is the first one's: the write that freed it handed it a RunTurn (TurnWriter),
        // which may still be queued behind this one. A turn that is not first joins the line instead of jumping it; the
        // turn ahead hands the thread on when it ends, and the retry is only a backstop.
        var first = thread?.Waiting.FirstOrDefault(q => q.Resume || !q.WaitForAgentIdle || !thread.HasParkedTurnForAgent(q.Agent));
        if (first is not null && first.TurnId != turn)
        {
            logger.LogInformation("Turn {TurnId} waits: turn {First} is first in line for the thread.", turn, first.TurnId);
            if (thread!.Waiting.All(q => q.TurnId != turn))
                w.Stream.AppendOne(new TurnWaiting(turn, cmd.TriggerMessageId, cmd.Agent, cmd.Mode, cmd.NamedPlainly, now,
                    WaitForAgentIdle: cmd.WaitForAgentIdle, ReasoningEffort: cmd.ReasoningEffort, ForceEscalate: cmd.ForceEscalate));
            return new ClaimResult(ClaimOutcome.RetryAfter, TurnSettings.Lease(settings.Timeout), interrupted);
        }

        await onTaken(w);
        return new ClaimResult(ClaimOutcome.Taken, TimeSpan.Zero, interrupted);
    }

    private static async Task<ClaimResult> ResumeAsync(TurnWrite w, Guid turn, Func<TurnWrite, ValueTask> onTaken,
        TurnSettings settings, DateTimeOffset now, ILogger logger, CancellationToken ct)
    {
        // Only a parked turn whose calls have all been answered resumes; anything else was already
        // resumed, finished, or is still waiting on someone.
        if (w.Record is not { Status: TurnStatus.AwaitingApproval, OpenCalls.Count: 0 })
        {
            logger.LogInformation("Turn {TurnId} has nothing to resume.", turn);
            return Done;
        }

        var interrupted = new List<InterruptedTurn>();
        if (await HolderAsync(w, turn, settings, now, interrupted, logger, ct) is { } holder)
        {
            // Wait in line like a start, marked as a resume: the turn that frees the thread hands it a ResumeTurn
            // (TurnWriter). The retry is only a backstop, due when the holder's lease ends.
            var record = w.Record;
            if (w.Stream.Aggregate?.Waiting.Any(q => q.TurnId == turn) != true)
                w.Stream.AppendOne(new TurnWaiting(turn, record.TriggerMessageId, record.Agent, record.Mode ?? TurnMode.Required,
                    record.NamedPlainly, now, Resume: true));
            var backstop = LeaseEnd(holder.Record, settings, holder.Lease)!.Value - now;
            return new ClaimResult(ClaimOutcome.RetryAfter, backstop < MinimumBackstop ? MinimumBackstop : backstop, []);
        }

        await onTaken(w);
        return new ClaimResult(ClaimOutcome.Taken, TimeSpan.Zero, interrupted);
    }

    /// <summary>
    /// The record (and in-place lease heartbeat) of another turn holding the thread inside its lease, which makes this
    /// one wait. A holder past its lease is closed as interrupted in this same commit, and the claim goes on (null).
    /// </summary>
    private static async Task<(TurnRecord Record, TurnLeaseRecord? Lease)?> HolderAsync(TurnWrite w, Guid turn, TurnSettings settings, DateTimeOffset now,
        List<InterruptedTurn> interrupted, ILogger logger, CancellationToken ct)
    {
        if (w.Stream.Aggregate?.ActiveTurn is not { } active || active == turn) return null;

        var batch = w.Outbox.Session!.CreateBatchQuery();
        var otherRead = batch.Load<TurnRecord>(active);
        var otherLeaseRead = batch.Load<TurnLeaseRecord>(active);
        await batch.Execute(ct);
        var other = await otherRead;
        var otherLease = await otherLeaseRead;
        // Parking lets go of the thread; a record that says so wins over a thread that missed it.
        if (other?.Status == TurnStatus.AwaitingApproval) return null;
        if (!Expired(other, settings, now, otherLease))
        {
            logger.LogInformation("Turn {TurnId} waits: turn {Active} holds the thread.", turn, active);
            return (other!, otherLease);
        }

        // The thread is held by a turn past its lease. Free it, and carry on in this same commit.
        logger.LogWarning("Turn {Active} held the thread past its lease; marking it interrupted.", active);
        w.Stream.AppendOne(new TurnFailed(active, "interrupted"));
        interrupted.Add(new InterruptedTurn(active, other?.Agent));
        return null;
    }
}
