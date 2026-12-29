using Wolverine;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

namespace Meshstead.Messages;

/// <summary>
/// Published via Wolverine's outbox when a Kanban board or card changes so org clients refresh after commit.
/// </summary>
[MessageIdentity("meshstead.board.changed.v1")]
public sealed record BoardChangedNotice(Guid OrgId, Guid BoardId, string Kind, Guid? CardId = null);

/// <summary>Marker for messages routed to <c>CardWorkflowSaga</c>, partitioned by <see cref="CardId"/>.</summary>
public interface ICardSagaMessage
{
    Guid CardId { get; }
}

/// <summary>Trigger or resume autonomous dispatch of a Kanban card via <c>CardWorkflowSaga</c>.</summary>
[MessageIdentity("meshstead.board.dispatch-card.v1")]
public sealed record DispatchCard(
    [property: SagaIdentity] Guid CardId,
    Guid BoardId,
    Guid TriggerPersonId,
    bool Manual = false) : ICardSagaMessage;

/// <summary>Notifies <c>CardWorkflowSaga</c> that its active turn is parked awaiting human approval.</summary>
[MessageIdentity("meshstead.board.card-turn-parked.v1")]
public sealed record CardTurnParked(
    [property: SagaIdentity] Guid CardId,
    Guid TurnId) : ICardSagaMessage;

/// <summary>Notifies <c>CardWorkflowSaga</c> that its parked turn resumed after human approval.</summary>
[MessageIdentity("meshstead.board.card-turn-resumed.v1")]
public sealed record CardTurnResumed(
    [property: SagaIdentity] Guid CardId,
    Guid TurnId) : ICardSagaMessage;

/// <summary>Notifies <c>CardWorkflowSaga</c> that its active turn finished (completed, failed, or passed).</summary>
[MessageIdentity("meshstead.board.card-turn-ended.v1")]
public sealed record CardTurnEnded(
    [property: SagaIdentity] Guid CardId,
    Guid TurnId,
    string Ending,
    Guid? ReplyMessageId = null) : ICardSagaMessage;

/// <summary>Notifies <c>CardWorkflowSaga</c> that a card was manually moved to a terminal or drafting column.</summary>
[MessageIdentity("meshstead.board.card-manually-moved.v1")]
public sealed record CardManuallyMoved(
    [property: SagaIdentity] Guid CardId,
    string NewColumn) : ICardSagaMessage;

/// <summary>Notifies <c>CardWorkflowSaga</c> that a card was deleted so any active saga completes immediately.</summary>
[MessageIdentity("meshstead.board.card-deleted.v1")]
public sealed record CardDeleted([property: SagaIdentity] Guid CardId) : ICardSagaMessage;

/// <summary>Watchdog timeout for an in-flight <c>CardWorkflowSaga</c> turn.</summary>
[MessageIdentity("meshstead.board.card-stall-timeout.v1")]
public sealed record CardStallTimeout(
    [property: SagaIdentity] Guid CardId,
    Guid TurnId) : TimeoutMessage(TimeSpan.FromMinutes(30)), ICardSagaMessage;

/// <summary>Watchdog timeout for a <c>CardWorkflowSaga</c> waiting on delegated subagents.</summary>
[MessageIdentity("meshstead.board.card-subagent-wait-timeout.v1")]
public sealed record CardSubagentWaitTimeout(
    [property: SagaIdentity] Guid CardId,
    Guid WaitId) : TimeoutMessage(TimeSpan.FromMinutes(30)), ICardSagaMessage;

/// <summary>
/// Non-starting retry timeout when a card dispatch is deferred by <c>board.MaxConcurrentDispatches</c>.
/// Tied to <see cref="AttemptId"/> so cancelled sagas cannot resurrect and stale retries are no-ops.
/// </summary>
[MessageIdentity("meshstead.board.card-dispatch-retry-timeout.v1")]
public sealed record CardDispatchRetryTimeout(
    [property: SagaIdentity] Guid CardId,
    Guid BoardId,
    Guid TriggerPersonId,
    bool Manual,
    Guid AttemptId) : TimeoutMessage(TimeSpan.FromSeconds(15)), ICardSagaMessage;

/// <summary>Notifies <c>CardWorkflowSaga</c> that a person commented on a card and wants the assignee notified.</summary>
[MessageIdentity("meshstead.board.card-comment-added.v1")]
public sealed record CardCommentAdded(
    [property: SagaIdentity] Guid CardId,
    Guid BoardId,
    Guid AuthorPersonId,
    string AuthorName,
    Guid CommentId,
    string Body) : ICardSagaMessage;

/// <summary>Notifies <c>CardWorkflowSaga</c> that a card-linked subagent finished and queued a follow-up turn.</summary>
[MessageIdentity("meshstead.board.card-subagent-completed.v1")]
public sealed record CardSubagentCompleted(
    [property: SagaIdentity] Guid CardId,
    Guid SubagentRunId,
    Guid FollowUpTurnId) : ICardSagaMessage;

/// <summary>Notifies <c>CardWorkflowSaga</c> that an agent @mentioned another agent during a card turn.</summary>
[MessageIdentity("meshstead.board.card-agent-mention.v1")]
public sealed record CardAgentMentionQueued(
    [property: SagaIdentity] Guid CardId,
    Guid TurnId,
    string AgentId,
    string FromAgentId) : ICardSagaMessage;
