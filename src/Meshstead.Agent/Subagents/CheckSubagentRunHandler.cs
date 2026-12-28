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
/// Lease watchdog for an in-flight <see cref="SubagentRun"/> step. Auto-resumes crashed or stalled runs
/// up to <see cref="SubagentSettings.MaxAutoResumes"/>, or parks them in <see cref="SubagentStatus.Paused"/>.
/// </summary>
public static class CheckSubagentRunHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<ConcurrencyException>().OrInner<ConcurrencyException>().RetryTimes(3);

    public static async Task Handle(
        CheckSubagentRun cmd,
        IDocumentStore store,
        IServiceScopeFactory scopes,
        TurnSettings turnSettings,
        SubagentSettings subagentSettings,
        TimeProvider clock,
        ILogger<CheckSubagentRun> logger,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await using var session = store.LightweightSession();

        var run = await session.LoadAsync<SubagentRun>(cmd.RunId, ct);
        if (run is null
            || run.Status != SubagentStatus.Running
            || run.Step >= cmd.ExpectedStep
            || run.LeaseId != cmd.LeaseId)
        {
            return;
        }

        var now = clock.GetUtcNow();
        if (run.LeaseExpiresAt is { } expiresAt && expiresAt > now)
        {
            var nextCheck = cmd with { LeaseExpiresAt = expiresAt };
            await MartenOutboxCommit.CommitWithMessagesAsync(
                scopes,
                session,
                async outbox => await outbox.ScheduleAsync(nextCheck, expiresAt),
                ct);
            return;
        }

        if (run.AutoResumeCount < subagentSettings.MaxAutoResumes)
        {
            run.AutoResumeCount++;
            var newLeaseId = Guid.NewGuid();
            var newLeaseExpiresAt = now + SubagentLease.Duration(turnSettings);
            run.LeaseId = newLeaseId;
            run.LeaseExpiresAt = newLeaseExpiresAt;
            run.NextRetryAt = null;
            run.RetryReason = null;
            session.Store(run);

            var stepToRun = run.PendingStep is { } pending && pending.Step == run.Step + 1
                ? pending.Step
                : run.Step + 1;
            var stepCmd = new RunSubagentStep(run.Id, stepToRun, LeaseId: newLeaseId);
            var checkCmd = new CheckSubagentRun(run.Id, stepToRun, newLeaseId, newLeaseExpiresAt);
            var notice = new ThreadActivityChangedNotice(run.ParentThreadId, run.RoomId);

            await MartenOutboxCommit.CommitWithMessagesAsync(
                scopes,
                session,
                async outbox =>
                {
                    await outbox.PublishAsync(stepCmd);
                    await outbox.ScheduleAsync(checkCmd, newLeaseExpiresAt);
                    await outbox.PublishAsync(notice);
                },
                ct);

            logger.LogWarning("Subagent run {RunId} lease expired on step {Step}; auto-resuming (attempt {AutoResume}/{MaxAuto}).",
                run.Id, stepToRun, run.AutoResumeCount, subagentSettings.MaxAutoResumes);
            return;
        }

        if (run.ActiveWindowStartedAt is { } anchor)
        {
            var delta = now - anchor;
            if (delta > TimeSpan.Zero)
                run.ActiveElapsed += delta;
            run.ActiveWindowStartedAt = null;
        }

        run.Status = SubagentStatus.Paused;
        run.LeaseId = null;
        run.LeaseExpiresAt = null;
        run.NextRetryAt = null;
        run.RetryReason = null;
        run.FailureReason = "Subagent lease expired after maximum automatic resume attempts.";
        session.Store(run);

        var parentNotice = new SubagentRunCompleted(run.Id, run.ParentThreadId);
        var activityNotice = new ThreadActivityChangedNotice(run.ParentThreadId, run.RoomId);
        await MartenOutboxCommit.CommitWithMessagesAsync(
            scopes,
            session,
            [parentNotice, activityNotice],
            ct);

        logger.LogWarning("Subagent run {RunId} parked in Paused after {MaxAuto} lease expirations.",
            run.Id, subagentSettings.MaxAutoResumes);
    }
}
