using JasperFx;
using Marten;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Microsoft.Extensions.Logging;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Agent.Subagents;

/// <summary>
/// Transitions a queued <see cref="SubagentRun"/> to <see cref="SubagentStatus.Running"/> and
/// dispatches its first step atomically via <see cref="IMartenOutbox"/>.
/// </summary>
public static class StartSubagentRunHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<ConcurrencyException>().OrInner<ConcurrencyException>().RetryTimes(3);

    public static async Task Handle(
        StartSubagentRun cmd,
        IDocumentSession session,
        IMartenOutbox outbox,
        TimeProvider clock,
        ILogger<StartSubagentRun> logger,
        CancellationToken ct)
    {
        outbox.Enroll(session);
        var run = await session.LoadAsync<SubagentRun>(cmd.RunId, ct);
        if (run is null || run.Status != SubagentStatus.Queued)
            return;

        var thread = await session.LoadAsync<ConversationThread>(run.ParentThreadId, ct);
        var room = await session.LoadAsync<Room>(run.RoomId, ct);
        var now = clock.GetUtcNow();

        if (thread is null or { Closed: true } || room is null or { Archived: true } or { Gone: true })
        {
            run.Status = SubagentStatus.Cancelled;
            run.FailureReason = "Parent thread or room is no longer active.";
            run.CompletedAt = now;
            session.Store(run);
            await session.SaveChangesAsync(ct);
            logger.LogInformation("Subagent run {RunId} cancelled before start: parent thread or room closed.", run.Id);
            return;
        }

        run.Status = SubagentStatus.Running;
        run.StartedAt = now;
        session.Store(run);
        await outbox.PublishAsync(new RunSubagentStep(run.Id, 1));
        await session.SaveChangesAsync(ct);
    }
}
