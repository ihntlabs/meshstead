using JasperFx;
using Marten;
using Meshstead.Messages;
using Meshstead.Subagents;
using Meshstead.Turns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Agent.Subagents;

/// <summary>
/// Resumes a <see cref="SubagentStatus.Paused"/> or <see cref="SubagentStatus.Failed"/> subagent run
/// from its last durable checkpoint, optionally extending <see cref="SubagentRun.MaxSteps"/>.
/// </summary>
public static class ResumeSubagentRunHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<ConcurrencyException>().OrInner<ConcurrencyException>().RetryTimes(3);

    public static async Task Handle(
        ResumeSubagentRun cmd,
        IDocumentStore store,
        IServiceScopeFactory scopes,
        TurnSettings turnSettings,
        SubagentSettings subagentSettings,
        TimeProvider clock,
        ILogger<ResumeSubagentRun> logger,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetService<IMartenOutbox>();
        await using var session = store.LightweightSession();
        outbox?.Enroll(session);

        var run = await session.LoadAsync<SubagentRun>(cmd.RunId, ct);
        if (run is null || !run.CanResume)
            return;

        if (run.ResumeCount >= subagentSettings.MaxManualResumes)
        {
            logger.LogWarning("Subagent run {RunId} reached max manual resumes ({Max}).", run.Id, subagentSettings.MaxManualResumes);
            return;
        }

        var now = clock.GetUtcNow();
        var newLeaseId = Guid.NewGuid();
        var newLeaseExpiresAt = now + SubagentLease.Duration(turnSettings);

        run.Status = SubagentStatus.Running;
        run.CompletionInjected = false;
        run.NextRetryAt = null;
        run.RetryReason = null;
        run.FailureReason = null;
        run.CompletedAt = null;
        run.ResumeCount++;
        if (cmd.AdditionalSteps > 0)
            run.MaxSteps = Math.Min(SubagentSettings.MaxAllowedStepBudget, run.MaxSteps + cmd.AdditionalSteps);
        run.ActiveElapsed = TimeSpan.Zero;
        run.ActiveWindowStartedAt = now;
        run.LeaseId = newLeaseId;
        run.LeaseExpiresAt = newLeaseExpiresAt;
        session.Store(run);

        var stepToRun = run.PendingStep is { } pending && pending.Step == run.Step + 1
            ? pending.Step
            : run.Step + 1;

        var stepCmd = new RunSubagentStep(run.Id, stepToRun, LeaseId: newLeaseId);
        var checkCmd = new CheckSubagentRun(run.Id, stepToRun, newLeaseId, newLeaseExpiresAt);
        var notice = new ThreadActivityChangedNotice(run.ParentThreadId, run.RoomId);

        if (outbox is not null)
        {
            await outbox.PublishAsync(stepCmd);
            await outbox.ScheduleAsync(checkCmd, newLeaseExpiresAt);
            await outbox.PublishAsync(notice);
            await session.SaveChangesAsync(ct);
        }
        else
        {
            await session.SaveChangesAsync(ct);
            if (scope.ServiceProvider.GetService<IMessageBus>() is { } bus)
            {
                await bus.PublishAsync(stepCmd);
                await bus.ScheduleAsync(checkCmd, newLeaseExpiresAt);
                await bus.PublishAsync(notice);
            }
        }

        logger.LogInformation("Resumed subagent run {RunId} at step {Step} (resume #{ResumeCount}, maxSteps {MaxSteps}).",
            run.Id, stepToRun, run.ResumeCount, run.MaxSteps);
    }
}
