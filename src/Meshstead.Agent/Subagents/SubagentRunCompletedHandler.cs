using System.Globalization;
using System.Text;
using JasperFx;
using Marten;
using Meshstead.Agents;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Turns;
using Microsoft.Extensions.Logging;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Agent.Subagents;

/// <summary>
/// Durable completion injection for finished subagent runs:
/// - If spawned from another subagent (<see cref="SubagentRun.ParentSubagentRunId"/>), injects the result
///   back into the parent subagent and resumes it atomically via <see cref="IMartenOutbox"/>.
/// - If spawned from a root conversation turn, appends an <see cref="AuthorKind.Subagent"/> message into the
///   parent thread and queues a <see cref="RunTurn"/> for the parent agent atomically via <see cref="IMartenOutbox"/>.
/// </summary>
public static class SubagentRunCompletedHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<ConcurrencyException>().OrInner<ConcurrencyException>().RetryTimes(3);

    public static async Task Handle(
        SubagentRunCompleted cmd,
        IDocumentSession session,
        IMartenOutbox outbox,
        TimeProvider clock,
        ILogger<SubagentRunCompleted> logger,
        CancellationToken ct)
    {
        outbox.Enroll(session);
        var run = await session.LoadAsync<SubagentRun>(cmd.RunId, ct);
        if (run is null || run.CompletionInjected)
            return;

        if (run.ParentSubagentRunId is { } parentSubId)
        {
            await InjectIntoParentSubagentAsync(run, parentSubId, session, outbox, logger, ct);
            return;
        }

        await InjectIntoParentThreadAsync(run, session, outbox, clock, logger, ct);
    }

    private static async Task InjectIntoParentSubagentAsync(
        SubagentRun child,
        Guid parentSubId,
        IDocumentSession session,
        IMartenOutbox outbox,
        ILogger logger,
        CancellationToken ct)
    {
        var parent = await session.LoadAsync<SubagentRun>(parentSubId, ct);
        if (parent is null || parent.Status is SubagentStatus.Completed or SubagentStatus.Failed or SubagentStatus.Cancelled)
        {
            child.CompletionInjected = true;
            session.Store(child);
            await session.SaveChangesAsync(ct);
            return;
        }

        var summary = FormatSubagentBody(child);
        if (!string.IsNullOrWhiteSpace(child.ParentSubagentCallId))
        {
            var call = parent.Steps.SelectMany(s => s.Calls).LastOrDefault(c => c.CallId == child.ParentSubagentCallId);
            if (call is not null)
            {
                call.Content = summary;
                call.Outcome = child.Status == SubagentStatus.Completed ? ToolOutcome.Succeeded : ToolOutcome.Failed;
            }
        }

        parent.PendingChildRunIds.RemoveAll(id => id == child.Id);
        child.CompletionInjected = true;
        session.Store(child);

        if (parent.PendingChildRunIds.Count == 0 && parent.Status == SubagentStatus.WaitingOnChild)
        {
            parent.Status = SubagentStatus.Running;
            await outbox.PublishAsync(new RunSubagentStep(parent.Id, parent.Step + 1));
        }
        session.Store(parent);
        await session.SaveChangesAsync(ct);
        logger.LogInformation("Injected child subagent {ChildId} completion into parent subagent {ParentId}.", child.Id, parent.Id);
    }

    private static async Task InjectIntoParentThreadAsync(
        SubagentRun run,
        IDocumentSession session,
        IMartenOutbox outbox,
        TimeProvider clock,
        ILogger logger,
        CancellationToken ct)
    {
        var room = await session.LoadAsync<Room>(run.RoomId, ct);
        if (room is null || room.OrgId != run.OrgId || room.Archived || room.Gone)
            return;
        if (!room.People.Contains(run.SpeakerId) || !room.Agents.Contains(run.ParentAgentId))
            return;

        var parentAgent = await session.LoadAsync<AgentDefinition>(run.ParentAgentId, ct);
        if (parentAgent is null || parentAgent.OrgId != run.OrgId)
            return;

        var targetAgent = run.TargetAgentId == run.ParentAgentId
            ? parentAgent
            : await session.LoadAsync<AgentDefinition>(run.TargetAgentId, ct);

        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(run.ParentThreadId, ct);
        if (stream.Aggregate is not { Closed: false } thread || thread.RoomId != room.Id)
            return;

        var now = clock.GetUtcNow();
        var messageId = Guid.NewGuid();
        var taskSummary = run.TaskPrompt.Length <= 120 ? run.TaskPrompt : run.TaskPrompt[..120] + "...";
        var targetName = targetAgent?.DisplayName ?? run.TargetAgentId;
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
            Subagent: post));

        var turnId = TurnIds.ForTrigger(messageId, run.ParentAgentId).Value;
        stream.AppendOne(new TurnQueued(turnId, run.ParentAgentId, messageId, TurnMode.Required));

        run.CompletionInjected = true;
        session.Store(run);

        await outbox.PublishAsync(new BroadcastMessage(messageId, run.ParentThreadId));
        await outbox.PublishAsync(new RunTurn(run.ParentThreadId, messageId, run.ParentAgentId, TurnMode.Required, NamedPlainly: false));
        await outbox.PublishAsync(new SettleCheckpoint(run.ParentThreadId, run.Id));
        await session.SaveChangesAsync(ct);

        logger.LogInformation("Subagent run {RunId} ({Status}, {Steps} steps) injected completion into thread {ThreadId}.",
            run.Id, run.Status, run.Step, run.ParentThreadId);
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
        return sb.ToString();
    }
}
