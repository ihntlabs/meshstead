using JasperFx;
using Marten;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Meshstead.Turns;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Agent.Subagents;

/// <summary>
/// Transitions a queued <see cref="SubagentRun"/> to <see cref="SubagentStatus.Running"/> and
/// dispatches its first step atomically inside Wolverine's transactional outbox.
/// </summary>
public static class StartSubagentRunHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<ConcurrencyException>().OrInner<ConcurrencyException>().RetryTimes(3);

    public static async Task<(SubagentRun?, ConversationThread?, Room?)> LoadAsync(
        StartSubagentRun cmd,
        IDocumentSession session,
        CancellationToken ct)
    {
        var run = await session.LoadAsync<SubagentRun>(cmd.RunId, ct);
        if (run is null || run.Status != SubagentStatus.Queued)
            return (null, null, null);

        var thread = await session.LoadAsync<ConversationThread>(run.ParentThreadId, ct);
        var room = await session.LoadAsync<Room>(run.RoomId, ct);
        return (run, thread, room);
    }

    public static HandlerContinuation Validate(SubagentRun? run) =>
        run is null ? HandlerContinuation.Stop : HandlerContinuation.Continue;

    public static OutgoingMessages Handle(
        StartSubagentRun cmd,
        SubagentRun run,
        ConversationThread? thread,
        Room? room,
        IDocumentSession session,
        TurnSettings turnSettings,
        TimeProvider clock,
        ILogger<StartSubagentRun> logger)
    {
        var now = clock.GetUtcNow();
        if (thread is null or { Closed: true } || room is null or { Archived: true } or { Gone: true })
        {
            run.Status = SubagentStatus.Cancelled;
            run.FailureReason = "Parent thread or room is no longer active.";
            run.CompletedAt = now;
            session.Store(run);
            logger.LogInformation("Subagent run {RunId} cancelled before start: parent thread or room closed.", run.Id);
            return [new ThreadActivityChangedNotice(run.ParentThreadId, run.RoomId)];
        }

        var leaseId = Guid.NewGuid();
        var leaseExpiresAt = now + SubagentLease.Duration(turnSettings);
        run.Status = SubagentStatus.Running;
        run.StartedAt = now;
        run.ActiveWindowStartedAt = now;
        run.LeaseId = leaseId;
        run.LeaseExpiresAt = leaseExpiresAt;
        run.LastCheckpointAt = now;
        session.Store(run);
        return
        [
            new RunSubagentStep(run.Id, 1, LeaseId: leaseId),
            new CheckSubagentRun(run.Id, 1, leaseId, leaseExpiresAt).DelayedFor(leaseExpiresAt - now),
            new ThreadActivityChangedNotice(run.ParentThreadId, run.RoomId),
        ];
    }
}
