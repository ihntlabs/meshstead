using JasperFx;
using Marten;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Jobs;

/// <summary>
/// Claims one job (A-frame: skill wolverine-handlers-a-frame-architecture, "Compound handler with validation"). Load reads the job,
/// its run's turn and, for a turn still queued, that turn's chat; it stops when the job is gone; <see cref="JobRuns.Claim"/> decides,
/// and its update is version-checked against the job as loaded here, so of two claims of one job only one commits and only one
/// <see cref="RunJob"/> leaves (in the same outbox). The org is not read: the tick already leaves paused orgs out, and the run checks
/// the org again on arrival.
/// </summary>
public static class ClaimJobHandler
{
    /// <summary>
    /// The loser of a claim race is dropped: the winner did the work, or the next tick will (skill wolverine-messaging-resiliency-policies,
    /// "Per-handler configuration via Configure(HandlerChain)").
    /// </summary>
    public static void Configure(HandlerChain chain)
    {
        // A close that lost a write beside the job (the outage, the room naming a new Briefs chat: a version check on any document but
        // the job, or a row inserted first) is tried again from the top, and joins what won, so the run is still closed by this tick
        // (Task 6). The typed filters match the exception itself or one nested in it, an AggregateException's included (skill
        // critterstack-troubleshooting-concurrency, "Wolverine error policies for the family"). First, so it is matched first.
        chain.OnException<ConcurrencyException>(BesideTheJob, "a lost write beside the job")
            .OrInner<ConcurrencyException>(BesideTheJob, "a lost write beside the job")
            .Or<DocumentAlreadyExistsException>().OrInner<DocumentAlreadyExistsException>()
            .RetryTimes(3);
        chain.OnException<ConcurrencyException>().Discard();
    }

    // A version check lost on a document other than the job (ConcurrencyException.DocType is the document type's full name).
    private static bool BesideTheJob(ConcurrencyException e) => e.DocType != typeof(Job).FullName;

    public static async Task<(Job?, TurnRecord?, ConversationThread?, JobScene?)> LoadAsync(ClaimJob claim, IDocumentSession session,
        TurnSettings turns, TimeProvider clock, CancellationToken ct)
    {
        // The tick acts for the job's owner already, and found the job by the id it holds: no owner check (JobStore.LoadAsync). The
        // turn's and the chat's ids come from the loaded job and turn, so they are read here rather than by an attribute.
        var job = await JobStore.LoadAsync(session, claim.JobId, ct);
        var turn = job?.Run?.TurnId is { } id ? await session.LoadAsync<TurnRecord>(id, ct) : null;
        var chat = turn is { Status: TurnStatus.Queued } ? await session.LoadAsync<ConversationThread>(turn.ThreadId, ct) : null;
        // Only a claim that may close the run (its lease lapsed, and it is not one that only renews) can post a notice: only then is the
        // job's world read and its Briefs chat locked (JobScene.LoadAsync). A plain renewal, every lease while a card waits, takes no lock.
        var now = clock.GetUtcNow();
        var closes = job?.Run is { } run && run.ClaimedAt <= now - JobLimits.Lease
            && !JobRuns.Renews(job, turn, chat, JobRuns.MaxRunAge(turns.ApprovalLifetime), now);
        if (!closes) return (job, turn, chat, null);
        var scene = await JobScene.LoadAsync(session, job!, ct);
        // The close is decided from the turn and its chat read again under the chat's lock, so a turn that started meanwhile is seen.
        turn = job!.Run!.TurnId is { } again ? await session.LoadAsync<TurnRecord>(again, ct) : null;
        chat = turn is { Status: TurnStatus.Queued } ? await session.LoadAsync<ConversationThread>(turn.ThreadId, ct) : null;
        return (job, turn, chat, scene);
    }

    public static HandlerContinuation Validate(Job? job) => job is null ? HandlerContinuation.Stop : HandlerContinuation.Continue;

    /// <summary>The bound on a held run comes from the configured card lifetime (<see cref="JobRuns.MaxRunAge"/>).</summary>
    public static (IStorageAction<Job>, IEnumerable<IMartenOp>, OutgoingMessages) Handle(ClaimJob claim, Job job, TurnRecord? turn,
        ConversationThread? chat, JobScene? scene, TurnSettings turns, TimeProvider clock) =>
        JobRuns.Claim(job, turn, chat, scene, JobRuns.MaxRunAge(turns.ApprovalLifetime), clock.GetUtcNow());
}
