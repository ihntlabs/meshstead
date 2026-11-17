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
        // A close that lost a write beside the job (the owner's outage, the room naming a new Briefs chat) to another run's close is tried
        // again from the top, and joins what won, so the run is still closed by this tick (Task 6). First, so it is matched first.
        chain.OnException(JobFailures.LostRaceBesideTheJob, "a lost outage or chat write").RetryTimes(3);
        chain.OnException<ConcurrencyException>().Discard();
    }

    public static async Task<(Job?, TurnRecord?, ConversationThread?, JobScene?)> LoadAsync(ClaimJob claim, IDocumentSession session,
        CancellationToken ct)
    {
        // The tick acts for the job's owner already, and found the job by the id it holds: no owner check (JobStore.LoadAsync). The
        // turn's and the chat's ids come from the loaded job and turn, so they are read here rather than by an attribute.
        var job = await JobStore.LoadAsync(session, claim.JobId, ct);
        // A run under way may be closed here, and its close may post a notice: the job's world is read, and its Briefs chat locked,
        // before the turn and its chat are, so they are read under that lock (JobScene.LoadAsync).
        var scene = job?.Run is not null ? await JobScene.LoadAsync(session, job, ct) : null;
        var turn = job?.Run?.TurnId is { } id ? await session.LoadAsync<TurnRecord>(id, ct) : null;
        var chat = turn is { Status: TurnStatus.Queued } ? await session.LoadAsync<ConversationThread>(turn.ThreadId, ct) : null;
        return (job, turn, chat, scene);
    }

    public static HandlerContinuation Validate(Job? job) => job is null ? HandlerContinuation.Stop : HandlerContinuation.Continue;

    /// <summary>The bound on a held run comes from the configured card lifetime (<see cref="JobRuns.MaxRunAge"/>).</summary>
    public static (IStorageAction<Job>, IEnumerable<IMartenOp>, OutgoingMessages) Handle(ClaimJob claim, Job job, TurnRecord? turn,
        ConversationThread? chat, JobScene? scene, TurnSettings turns, TimeProvider clock) =>
        JobRuns.Claim(job, turn, chat, scene, JobRuns.MaxRunAge(turns.ApprovalLifetime), clock.GetUtcNow());
}
