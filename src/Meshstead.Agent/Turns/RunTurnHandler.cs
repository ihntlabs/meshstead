using Marten;
using Microsoft.Extensions.Logging;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Wolverine;
using Wolverine.Runtime;

namespace Meshstead.Turns;

/// <summary>
/// The start of a turn: claim the thread, and nothing else. The claim commits <c>TurnStarted</c> together
/// with the first <see cref="DecideNext"/> and the turn's watchdog (<see cref="CheckTurn"/>, due when the
/// lease would end), so a turn that is started always has its next step on the way. The model is called
/// by <see cref="DecideNextHandler"/>, in a message of its own.
/// </summary>
public static class RunTurnHandler
{
    public static async Task<OutgoingMessages> Handle(
        RunTurn cmd,
        IDocumentStore store,
        IOrgSnapshotSource snapshots,
        ITurnNotifier notifier,
        TurnWriter writer,
        TurnSettings settings,
        TimeProvider clock,
        Envelope envelope,
        ILogger<RunTurn> logger,
        CancellationToken ct,
        TurnDrainCoordinator? drain = null)
    {
        IDisposable? drainLease = null;
        if (drain is not null && !drain.TryEnterStep(out drainLease))
        {
            logger.LogInformation("Deferring turn start for thread {ThreadId} because shutdown drain is active.", cmd.ThreadId);
            return [cmd.DelayedFor(TurnDrainCoordinator.DeferDelay)];
        }

        using (drainLease)
            return await ExecuteAsync(cmd, store, snapshots, notifier, writer, settings, clock, envelope, logger, ct);
    }

    private static async Task<OutgoingMessages> ExecuteAsync(
        RunTurn cmd,
        IDocumentStore store,
        IOrgSnapshotSource snapshots,
        ITurnNotifier notifier,
        TurnWriter writer,
        TurnSettings settings,
        TimeProvider clock,
        Envelope envelope,
        ILogger<RunTurn> logger,
        CancellationToken ct)
    {
        TurnContext ctx;
        Dictionary<string, string> agentNames;
        var agentHop = 0;
        var forceEscalate = false;
        string? primaryProvider = null;
        string? primaryModel = null;

        var agentRuntime = AgentRuntimeKind.Native;
        await using (var q = store.QuerySession())
        {
            var trigger = await q.LoadAsync<MessageRecord>(cmd.TriggerMessageId, ct);
            var room = trigger is null ? null : await q.LoadAsync<Room>(trigger.RoomId, ct);
            if (room is { Archived: true } or { Gone: true })
            {
                logger.LogInformation("Turn for message {MessageId} skipped: its room is archived or gone.", cmd.TriggerMessageId);
                await LeaveTheLineAsync(cmd, writer, ct, clearPending: trigger is not { AuthorKind: AuthorKind.Job });
                return [];
            }
            if (trigger is null || room is null || trigger.ThreadId != cmd.ThreadId || !AgentId.TryParse(cmd.Agent, out var agentId))
            {
                logger.LogWarning("Turn for message {MessageId} skipped: trigger, room or agent missing.", cmd.TriggerMessageId);
                await LeaveTheLineAsync(cmd, writer, ct, clearPending: trigger is not { AuthorKind: AuthorKind.Job });
                return [];
            }

            var agent = await q.LoadAsync<AgentDefinition>(cmd.Agent, ct);
            if (!AgentRules.CanRun(agent, room.OrgId))
            {
                logger.LogWarning("Turn for message {MessageId} skipped: agent {Agent} not found or archived.", cmd.TriggerMessageId, cmd.Agent);
                await LeaveTheLineAsync(cmd, writer, ct, clearPending: trigger is not { AuthorKind: AuthorKind.Job });
                return [];
            }

            var org = await snapshots.GetAsync(new OrgId(room.OrgId), ct);
            try
            {
                ctx = TurnContextBuilder.Build(trigger, room, org, agentId, agentDefinition: agent, turnId: cmd.TurnId is { } tid ? new TurnId(tid) : null);
            }
            catch (InvalidOperationException e)
            {
                logger.LogWarning("Turn for message {MessageId} skipped: {Reason}", cmd.TriggerMessageId, e.Message);
                await LeaveTheLineAsync(cmd, writer, ct, clearPending: trigger is not { AuthorKind: AuthorKind.Job });
                return [];
            }

            agentRuntime = agent.Runtime;
            agentHop = trigger.AuthorKind == AuthorKind.Agent ? trigger.AgentHop + 1 : 0;
            forceEscalate = cmd.ForceEscalate && agent.EscalationModel is not null;
            primaryProvider = agent.Provider;
            primaryModel = agent.Model;
            agentNames = (await q.Query<AgentDefinition>().Where(a => a.OrgId == room.OrgId).ToListAsync(ct))
                .ToDictionary(a => a.Id, a => a.DisplayName);
        }

        JobSpans.Tag(WolverineTracing.MessageActivity(envelope), ctx);
        var lease = TurnSettings.Lease(settings.Timeout);
        var claim = await ThreadClaim.TakeAsync(writer, cmd.ThreadId, ctx.Turn.Value, ClaimKind.Start, cmd, async w =>
        {
            var now = clock.GetUtcNow();
            // The audience is pinned here, when the turn starts: who it speaks to for the rest of its life.
            // So is who set it going: a job's turn stays the job's, whatever becomes of the job.
            w.Stream.AppendOne(new TurnStarted(ctx.Turn.Value, ctx.Speaker.Value, ctx.Agent.Value, cmd.TriggerMessageId, cmd.Mode, now, cmd.NamedPlainly,
                [.. ctx.Audience.Select(p => p.Value).Order()], [.. ctx.InitiatedBy], AgentHop: agentHop, ReasoningEffort: cmd.ReasoningEffort,
                Escalated: forceEscalate,
                SwitchFromProvider: forceEscalate ? primaryProvider : null,
                SwitchFromModel: forceEscalate ? primaryModel : null));
            await w.Outbox.PublishAsync(FirstStepMessage(agentRuntime, cmd.ThreadId, ctx.Turn.Value));
            await w.Outbox.ScheduleAsync(new CheckTurn(cmd.ThreadId, ctx.Turn.Value), now + lease);
        }, settings, clock, logger, ct);

        // Each turn the claim closed (another holding the chat, or this one, redelivered past its lease) is announced from its own
        // record, to its own pinned audience: not with this start's context, whose audience is the room now.
        await TurnNotices.InterruptedAsync(store, notifier, logger, claim.Interrupted, agentNames, ct);
        switch (claim.Outcome)
        {
            case ClaimOutcome.RetryAfter:
                // Nothing written: the same message comes back later and claims again.
                return [cmd.DelayedFor(claim.Delay)];
            case ClaimOutcome.Done:
                return [];
        }

        // An optional turn shows nothing at its start: its bubble comes with its first tool line, or its reply comes alone, so no
        // typing bubble ends in nothing.
        if (cmd.Mode != TurnMode.Optional) await TurnNotices.NotifyAsync(logger, () => notifier.TurnStarted(ctx));
        return [];
    }

    internal static object FirstStepMessage(AgentRuntimeKind runtime, Guid threadId, Guid turnId) => runtime switch
    {
        AgentRuntimeKind.ExternalAcp => new RunExternalAgentTurn(threadId, turnId),
        AgentRuntimeKind.ExternalA2a => new RunA2aAgentTurn(threadId, turnId),
        _ => new DecideNext(threadId, turnId, 1),
    };

    /// <summary>
    /// A turn that can't run (its trigger, room or agent is gone, or the speaker or agent left the room) must
    /// not stay in the thread's waiting line or (for non-job turns) pending turns: at the line's head it would
    /// hold up the turns behind it, and in <see cref="ConversationThread.PendingTurns"/> it would keep
    /// <see cref="ConversationThread.HasInFlightTurn"/> true. Unstarted, non-waiting job turns leave their
    /// record <see cref="TurnStatus.Queued"/> so <c>JobRuns</c> reports them as not started.
    /// </summary>
    private static async Task LeaveTheLineAsync(RunTurn cmd, TurnWriter writer, CancellationToken ct, bool clearPending)
    {
        var turn = cmd.TurnId ?? TurnIds.ForTrigger(cmd.TriggerMessageId, cmd.Agent).Value;
        await writer.WriteAsync(cmd.ThreadId, turn, r => r is null || r.Status == TurnStatus.Queued, w =>
        {
            if (w.Stream.Aggregate?.Waiting.Any(q => q.TurnId == turn) == true
                || (clearPending && w.Stream.Aggregate?.PendingTurns.ContainsKey(turn) == true))
                w.Stream.AppendOne(new TurnSkipped(turn, cmd.Agent, cmd.TriggerMessageId, "cannot-run"));
            return ValueTask.CompletedTask;
        }, ct);
    }
}
