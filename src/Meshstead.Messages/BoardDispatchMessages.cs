using Wolverine;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

namespace Meshstead.Messages;

/// <summary>
/// Published via Wolverine's outbox when a Kanban board or card changes so org clients refresh after commit.
/// </summary>
[MessageIdentity("meshstead.board.changed.v1")]
public sealed record BoardChangedNotice(Guid OrgId, Guid BoardId, string Kind, Guid? CardId = null);

/// <summary>Trigger or resume autonomous dispatch of a Kanban card via <c>CardWorkflowSaga</c>.</summary>
public sealed record DispatchCard(
    [property: SagaIdentity] Guid CardId,
    Guid BoardId,
    Guid TriggerPersonId,
    bool Manual = false);

/// <summary>Notifies <c>CardWorkflowSaga</c> that its active turn is parked awaiting human approval.</summary>
public sealed record CardTurnParked(
    [property: SagaIdentity] Guid CardId,
    Guid TurnId);

/// <summary>Notifies <c>CardWorkflowSaga</c> that its active turn finished (completed, failed, or passed).</summary>
public sealed record CardTurnEnded(
    [property: SagaIdentity] Guid CardId,
    Guid TurnId,
    string Ending,
    Guid? ReplyMessageId = null);

/// <summary>Notifies <c>CardWorkflowSaga</c> that a card was manually moved to a terminal or drafting column.</summary>
public sealed record CardManuallyMoved(
    [property: SagaIdentity] Guid CardId,
    string NewColumn);

/// <summary>Watchdog timeout for an in-flight <c>CardWorkflowSaga</c> turn.</summary>
public sealed record CardStallTimeout(
    [property: SagaIdentity] Guid CardId,
    Guid TurnId) : TimeoutMessage(TimeSpan.FromMinutes(30));

/// <summary>Notifies <c>CardWorkflowSaga</c> that a person commented on a card and wants the assignee notified.</summary>
public sealed record CardCommentAdded(
    [property: SagaIdentity] Guid CardId,
    Guid BoardId,
    Guid AuthorPersonId,
    string AuthorName,
    Guid CommentId,
    string Body);

/// <summary>Notifies <c>CardWorkflowSaga</c> that a card-linked subagent finished and queued a follow-up turn.</summary>
public sealed record CardSubagentCompleted(
    [property: SagaIdentity] Guid CardId,
    Guid SubagentRunId,
    Guid FollowUpTurnId);

/// <summary>Notifies <c>CardWorkflowSaga</c> that an agent @mentioned another agent during a card turn.</summary>
[MessageIdentity("meshstead.board.card-agent-mention.v1")]
public sealed record CardAgentMentionQueued(
    [property: SagaIdentity] Guid CardId,
    Guid TurnId,
    string AgentId,
    string FromAgentId);
