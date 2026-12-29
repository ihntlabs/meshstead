using System.Globalization;
using System.Text;
using JasperFx;
using JasperFx.Events;
using Marten;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Turns;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Agent.Subagents;

public sealed record LoadedSubagentCompletion(
    SubagentRun Run,
    SubagentRun? ParentRun = null,
    SubagentStepRecord? ParentCallStep = null,
    Room? Room = null,
    string? TargetAgentName = null,
    IEventStream<ConversationThread>? ThreadStream = null,
    Guid? OrphanedCardId = null);

/// <summary>
/// Durable completion injection for finished subagent runs using Wolverine's transactional outbox:
/// - If spawned from another subagent (<see cref="SubagentRun.ParentSubagentRunId"/>), injects the result
///   back into the parent subagent and resumes it atomically.
/// - If spawned from a root conversation turn, appends an <see cref="AuthorKind.Subagent"/> message into the
///   parent thread and queues a <see cref="RunTurn"/> for the parent agent atomically.
/// </summary>
public static class SubagentRunCompletedHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<ConcurrencyException>().OrInner<ConcurrencyException>().RetryTimes(3);

    public static async Task<LoadedSubagentCompletion?> LoadAsync(
        SubagentRunCompleted cmd,
        IDocumentSession session,
        CancellationToken ct)
    {
        var run = await session.LoadAsync<SubagentRun>(cmd.RunId, ct);
        if (run is null || run.CompletionInjected)
            return null;

        if (run.ParentSubagentRunId is { } parentSubId)
        {
            var parent = await session.LoadAsync<SubagentRun>(parentSubId, ct);
            SubagentStepRecord? parentCallStep = null;
            if (parent is not null && !string.IsNullOrWhiteSpace(run.ParentSubagentCallId))
            {
                var parentSteps = await ThreadActivityReader.StepsOfRunAsync(session, parentSubId, ct);
                parentCallStep = parentSteps.LastOrDefault(s => s.Calls.Any(c => c.CallId == run.ParentSubagentCallId));
            }
            return new LoadedSubagentCompletion(run, ParentRun: parent, ParentCallStep: parentCallStep);
        }

        var batch = session.CreateBatchQuery();
        var roomRead = batch.Load<Room>(run.RoomId);
        var parentAgentRead = batch.Load<AgentDefinition>(run.ParentAgentId);
        var targetAgentRead = run.TargetAgentId == run.ParentAgentId
            ? null
            : batch.Load<AgentDefinition>(run.TargetAgentId);
        await batch.Execute(ct);

        var room = await roomRead;
        if (room is null || room.OrgId != run.OrgId || room.Archived || room.Gone
            || !room.People.Contains(run.SpeakerId) || !room.Agents.Contains(run.ParentAgentId))
            return await OrphanedOrNullAsync(session, run, ct);

        var parentAgent = await parentAgentRead;
        if (!AgentRules.CanRun(parentAgent, run.OrgId))
            return await OrphanedOrNullAsync(session, run, ct);

        var targetAgent = targetAgentRead is null
            ? parentAgent
            : await targetAgentRead;

        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(run.ParentThreadId, ct);
        if (stream.Aggregate is not { Closed: false } thread || thread.RoomId != room.Id)
            return await OrphanedOrNullAsync(session, run, ct);

        return new LoadedSubagentCompletion(
            run,
            Room: room,
            TargetAgentName: targetAgent?.DisplayName ?? run.TargetAgentId,
            ThreadStream: stream);
    }

    private static async Task<LoadedSubagentCompletion?> OrphanedOrNullAsync(
        IDocumentSession session,
        SubagentRun run,
        CancellationToken ct)
    {
        var card = await session.Query<WorkCard>()
            .FirstOrDefaultAsync(c => c.OrgId == run.OrgId && c.LinkedThreadId == run.ParentThreadId, ct);
        return card is null ? null : new LoadedSubagentCompletion(run, OrphanedCardId: card.Id);
    }

    public static HandlerContinuation Validate(LoadedSubagentCompletion? loaded) =>
        loaded is null ? HandlerContinuation.Stop : HandlerContinuation.Continue;

    public static OutgoingMessages Handle(
        SubagentRunCompleted cmd,
        LoadedSubagentCompletion loaded,
        IDocumentSession session,
        TurnSettings turnSettings,
        TimeProvider clock,
        ILogger<SubagentRunCompleted> logger)
    {
        var run = loaded.Run;
        if (loaded.OrphanedCardId is { } orphanedCardId)
        {
            if (run.Status != SubagentStatus.Paused)
            {
                run.CompletionInjected = true;
                session.Store(run);
            }
            return [new CardSubagentCompleted(orphanedCardId, run.Id, Guid.Empty)];
        }

        if (run.ParentSubagentRunId is not null)
            return InjectIntoParentSubagent(run, loaded.ParentRun, loaded.ParentCallStep, session, turnSettings, clock, logger);

        return InjectIntoParentThread(run, loaded.Room!, loaded.TargetAgentName!, loaded.ThreadStream!, session, clock, logger);
    }

    private static OutgoingMessages InjectIntoParentSubagent(
        SubagentRun child,
        SubagentRun? parent,
        SubagentStepRecord? parentCallStep,
        IDocumentSession session,
        TurnSettings turnSettings,
        TimeProvider clock,
        ILogger logger)
    {
        if (parent is null || parent.Status is SubagentStatus.Completed or SubagentStatus.Failed or SubagentStatus.Cancelled)
        {
            if (child.Status != SubagentStatus.Paused)
            {
                child.CompletionInjected = true;
                session.Store(child);
            }
            return [];
        }

        var summary = FormatSubagentBody(child);
        if (!string.IsNullOrWhiteSpace(child.ParentSubagentCallId) && parentCallStep is not null)
        {
            var call = parentCallStep.Calls.LastOrDefault(c => c.CallId == child.ParentSubagentCallId);
            if (call is not null)
            {
                call.Content = summary;
                call.ContentId = null;
                call.ContentLength = null;
                call.CutAtChars = null;
                call.Outcome = child.Status == SubagentStatus.Completed ? ToolOutcome.Succeeded : ToolOutcome.Failed;
                session.Store(parentCallStep);
            }
        }

        parent.PendingChildRunIds.RemoveAll(id => id == child.Id);
        if (child.Status != SubagentStatus.Paused)
        {
            child.CompletionInjected = true;
            session.Store(child);
        }

        var outgoing = new OutgoingMessages();
        if (parent.PendingChildRunIds.Count == 0 && parent.Status == SubagentStatus.WaitingOnChild)
        {
            var now = clock.GetUtcNow();
            var leaseId = Guid.NewGuid();
            var leaseExpiresAt = now + SubagentLease.Duration(turnSettings);
            parent.Status = SubagentStatus.Running;
            parent.ActiveWindowStartedAt = now;
            parent.LeaseId = leaseId;
            parent.LeaseExpiresAt = leaseExpiresAt;
            var nextStep = parent.Step + 1;
            outgoing.Add(new RunSubagentStep(parent.Id, nextStep, LeaseId: leaseId));
            outgoing.Add(new CheckSubagentRun(parent.Id, nextStep, leaseId, leaseExpiresAt).DelayedFor(leaseExpiresAt - now));
        }
        outgoing.Add(new ThreadActivityChangedNotice(child.ParentThreadId, child.RoomId));
        session.Store(parent);
        logger.LogInformation("Injected child subagent {ChildId} ({Status}) into parent subagent {ParentId}.", child.Id, child.Status, parent.Id);
        return outgoing;
    }

    private static OutgoingMessages InjectIntoParentThread(
        SubagentRun run,
        Room room,
        string targetName,
        IEventStream<ConversationThread> stream,
        IDocumentSession session,
        TimeProvider clock,
        ILogger logger)
    {
        var thread = stream.Aggregate!;
        var now = clock.GetUtcNow();
        var messageId = Guid.NewGuid();
        var taskSummary = run.TaskPrompt.Length <= 120 ? run.TaskPrompt : run.TaskPrompt[..120] + "...";
        var post = new SubagentPost(
            run.Id,
            run.TargetAgentId,
            targetName,
            run.Status.ToString(),
            run.Depth,
            run.Step,
            taskSummary,
            run.SpeakerId);

        var text = FormatSubagentBody(run);
        var boardCardId = run.BoardCardId ?? Initiators.BoardCardOf(run.InitiatedBy);

        stream.AppendOne(new MessagePosted(
            messageId,
            run.ParentThreadId,
            room.Id,
            room.OrgId,
            AuthorKind.Subagent,
            run.Id.ToString("N"),
            text,
            Scope.Room(new RoomId(room.Id)).ToString(),
            now,
            TurnId: null,
            OffRecord: thread.OffRecord,
            Subagent: post,
            BoardCardId: boardCardId));

        var turnId = TurnIds.ForTrigger(messageId, run.ParentAgentId).Value;
        stream.AppendOne(new TurnQueued(turnId, run.ParentAgentId, messageId, TurnMode.Required));

        if (run.Status != SubagentStatus.Paused)
        {
            run.CompletionInjected = true;
            session.Store(run);
        }

        logger.LogInformation("Subagent run {RunId} ({Status}, {Steps} steps) injected notice into thread {ThreadId}.",
            run.Id, run.Status, run.Step, run.ParentThreadId);

        var outgoing = new OutgoingMessages
        {
            new BroadcastMessage(messageId, run.ParentThreadId),
            new RunTurn(run.ParentThreadId, messageId, run.ParentAgentId, TurnMode.Required, NamedPlainly: false, WaitForAgentIdle: true),
            new SettleCheckpoint(run.ParentThreadId, run.Id),
            new ThreadActivityChangedNotice(run.ParentThreadId, room.Id),
        };
        if (boardCardId is { } cid)
            outgoing.Add(new CardSubagentCompleted(cid, run.Id, turnId));
        return outgoing;
    }

    public static string FormatSubagentBody(SubagentRun run)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"Subagent task {run.Id} ({run.TargetAgentId}, depth {run.Depth}/{run.MaxDepth}, {run.Step}/{run.MaxSteps} steps) finished with status {run.Status}.");

        var body = run.Status == SubagentStatus.Completed
            ? run.ResultSummary
            : run.FailureReason ?? run.ResultSummary;

        if (!string.IsNullOrWhiteSpace(body))
        {
            var trimmed = body.Length <= SubagentDelegationPolicy.MaxResultChars
                ? body
                : body[..SubagentDelegationPolicy.MaxResultChars] + "\n[truncated]";
            sb.Append("\n\n").Append(trimmed);
        }
        if (run.Status == SubagentStatus.Paused)
        {
            sb.Append("\n\n")
                .Append(CultureInfo.InvariantCulture,
                    $"This subagent is paused at step {run.Step}/{run.MaxSteps} with its checkpoint preserved. You can resume it via `delegate_task` with `resume_run_id: \"{run.Id}\"` (or from the thread activity card).");
        }
        return sb.ToString();
    }
}
