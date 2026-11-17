using JasperFx;
using Marten;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine;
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
    public static void Configure(HandlerChain chain) => chain.OnException<ConcurrencyException>().Discard();

    public static async Task<(Job?, TurnRecord?, ConversationThread?)> LoadAsync(ClaimJob claim, IDocumentSession session, CancellationToken ct)
    {
        // The tick acts for the job's owner already, and found the job by the id it holds: no owner check (JobStore.LoadAsync). The
        // turn's and the chat's ids come from the loaded job and turn, so they are read here rather than by an attribute.
        var job = await JobStore.LoadAsync(session, claim.JobId, ct);
        var turn = job?.Run?.TurnId is { } id ? await session.LoadAsync<TurnRecord>(id, ct) : null;
        var chat = turn is { Status: TurnStatus.Queued } ? await session.LoadAsync<ConversationThread>(turn.ThreadId, ct) : null;
        return (job, turn, chat);
    }

    public static HandlerContinuation Validate(Job? job) => job is null ? HandlerContinuation.Stop : HandlerContinuation.Continue;

    /// <summary>The bound on a held run comes from the configured card lifetime (<see cref="JobRuns.MaxRunAge"/>).</summary>
    public static (IStorageAction<Job>, OutgoingMessages) Handle(ClaimJob claim, Job job, TurnRecord? turn, ConversationThread? chat,
        TurnSettings turns, TimeProvider clock) =>
        JobRuns.Claim(job, turn, chat, JobRuns.MaxRunAge(turns.ApprovalLifetime), clock.GetUtcNow());
}
