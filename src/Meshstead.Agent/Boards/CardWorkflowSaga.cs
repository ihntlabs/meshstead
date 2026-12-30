using System.Text;
using Marten;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Turns;
using Wolverine;

namespace Meshstead.Agent.Boards;

/// <summary>
/// Durable Wolverine saga orchestrating a Kanban card's autonomous execution lifecycle:
/// single-flight turn dispatch on <c>Ready</c> (or manual trigger), board-wide concurrency gating,
/// optional <c>InReview</c> QA handoff, handoff-cap circuit breaking, mid-flight manual cancellation,
/// and a 30-minute stall watchdog.
/// </summary>
public sealed class CardWorkflowSaga : Saga
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid BoardId { get; set; }
    public Guid RoomId { get; set; }
    public Guid? LinkedThreadId { get; set; }
    public Guid? ActiveTurnId { get; set; }
    public Guid? PendingRetryAttemptId { get; set; }
    public string? CurrentAgentId { get; set; }
    public Guid TriggerPersonId { get; set; }
    public int HandoffCount { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public List<Guid> PendingTurnIds { get; set; } = [];
    public bool WaitingForSubagents { get; set; }
    public bool Parked { get; set; }
    public Guid? SubagentWaitId { get; set; }

    public async Task<OutgoingMessages> StartOrHandleAsync(
        DispatchCard cmd,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct,
        ISpendCapEnforcer? spendCaps = null)
    {
        var isNew = Id == Guid.Empty;
        if (isNew)
        {
            Id = cmd.CardId;
            BoardId = cmd.BoardId;
            TriggerPersonId = cmd.TriggerPersonId;
            StartedAt = clock.GetUtcNow();
        }

        PendingRetryAttemptId = null;
        var cascade = await ExecuteDispatchAsync(this, cmd, session, clock, ct, spendCaps);
        if (isNew && ActiveTurnId is null && PendingRetryAttemptId is null && !IsCompleted())
        {
            // Not eligible and no retry scheduled: don't persist an empty saga.
            MarkCompleted();
        }
        return cascade;
    }

    public async Task<OutgoingMessages> StartOrHandleAsync(
        CardCommentAdded cmd,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct,
        ISpendCapEnforcer? spendCaps = null)
    {
        var isNew = Id == Guid.Empty;
        if (isNew)
        {
            Id = cmd.CardId;
            BoardId = cmd.BoardId;
            TriggerPersonId = cmd.AuthorPersonId;
            StartedAt = clock.GetUtcNow();
        }

        var cascade = new OutgoingMessages();
        var card = await session.LoadAsync<WorkCard>(cmd.CardId, ct);
        var board = card is null ? null : await session.LoadAsync<WorkBoard>(card.BoardId, ct);
        if (card is null || board is null || board.Archived || card.Column == CardColumn.Done)
        {
            if (isNew || (ActiveTurnId is null && PendingTurnIds.Count == 0 && !WaitingForSubagents))
                MarkCompleted();
            return cascade;
        }

        var targetAgentId = card.Assignee is { Kind: AssigneeKind.Agent } assignee
            ? assignee.Id
            : board.CoordinatorAgentId;
        if (string.IsNullOrWhiteSpace(targetAgentId))
        {
            if (isNew) MarkCompleted();
            return cascade;
        }

        var agent = await session.LoadAsync<AgentDefinition>(targetAgentId, ct);
        if (!AgentRules.CanRun(agent, board.OrgId))
        {
            if (isNew) MarkCompleted();
            return cascade;
        }

        var now = clock.GetUtcNow();
        var triggerPersonId = cmd.AuthorPersonId != Guid.Empty
            ? cmd.AuthorPersonId
            : (TriggerPersonId != Guid.Empty
                ? TriggerPersonId
                : (Guid.TryParse(board.CreatedById, out var creatorId) ? creatorId : Guid.Empty));
        if (spendCaps is not null && agent!.Runtime == AgentRuntimeKind.Native)
        {
            var chain = agent.Chain.Select(c => (c.Provider, c.Model)).ToList();
            var (allowedEntry, verdict) = await spendCaps.FindFirstAllowedChainEntryAsync(
                board.OrgId, triggerPersonId != Guid.Empty ? triggerPersonId : null, chain, ct: ct);
            if (allowedEntry is null && verdict.Blocked)
            {
                card.LastDispatchSummary = verdict.UserMessage;
                card.UpdatedAt = now;
                if (ActiveTurnId is null)
                {
                    card.DispatchStatus = CardDispatchStatus.Failed;
                    card.ActiveDispatchTurnId = null;
                    PendingTurnIds.Clear();
                    WaitingForSubagents = false;
                    SubagentWaitId = null;
                    PendingRetryAttemptId = null;
                    MarkCompleted();
                }
                session.Store(card);
                cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
                return cascade;
            }
        }
        var room = await ResolveOrCreateRoomAsync(session, board, agent, triggerPersonId, now, ct);
        if (room is null)
        {
            if (isNew) MarkCompleted();
            return cascade;
        }

        var (threadId, existingThread) = await ResolveLinkedThreadAsync(session, card, room, ct);
        PinWorkspaceKey(card, room, agent.Id, triggerPersonId);

        var messageId = Guid.NewGuid();
        var turnId = TurnIds.ForTrigger(messageId, agent.Id).Value;
        var promptText = BuildCommentPrompt(card, cmd.AuthorName, cmd.Body);
        var posted = new MessagePosted(
            messageId,
            threadId,
            room.Id,
            board.OrgId,
            AuthorKind.Person,
            triggerPersonId.ToString(),
            promptText,
            Scope.Room(new RoomId(room.Id)).ToString(),
            now,
            TurnId: null,
            BoardCardId: card.Id);
        var queued = new TurnQueued(turnId, agent.Id, messageId, TurnMode.Required);

        if (existingThread)
        {
            var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
            if (stream.Aggregate is not { Closed: false })
            {
                if (isNew && ActiveTurnId is null && PendingRetryAttemptId is null)
                    MarkCompleted();
                return cascade;
            }
            stream.AppendMany(posted, queued);
        }
        else
        {
            var title = $"Card #{card.Number}: {card.Title}";
            if (title.Length > 120) title = title[..117] + "...";
            session.Events.StartStream<ConversationThread>(
                threadId,
                new ThreadStarted(threadId, room.Id, room.OrgId, title, triggerPersonId),
                posted,
                queued);
        }

        card.LinkedRoomId = room.Id;
        card.LinkedThreadId = threadId;
        card.UpdatedAt = now;

        OrgId = board.OrgId;
        BoardId = board.Id;
        RoomId = room.Id;
        LinkedThreadId = threadId;
        CurrentAgentId = agent.Id;
        TriggerPersonId = triggerPersonId;

        if (ActiveTurnId is null)
        {
            ActiveTurnId = turnId;
            Parked = false;
            WaitingForSubagents = false;
            SubagentWaitId = null;
            card.DispatchStatus = CardDispatchStatus.Running;
            card.ActiveDispatchTurnId = turnId;
            card.LastDispatchSummary = $"Responding to comment ({agent.DisplayName})";
            cascade.Add(new CardStallTimeout(card.Id, turnId));
        }
        else
        {
            PendingTurnIds.Add(turnId);
        }

        session.Store(card);
        cascade.Add(new BroadcastMessage(messageId, threadId));
        cascade.Add(new RunTurn(threadId, messageId, agent.Id, TurnMode.Required, NamedPlainly: true));
        cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
        return cascade;
    }

    public async Task<OutgoingMessages> HandleAsync(
        CardSubagentCompleted msg,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var cascade = new OutgoingMessages();
        var card = await session.LoadAsync<WorkCard>(Id, ct);
        if (card is null)
        {
            MarkCompleted();
            return cascade;
        }

        var now = clock.GetUtcNow();
        WaitingForSubagents = false;
        SubagentWaitId = null;
        if (msg.FollowUpTurnId == Guid.Empty)
        {
            card.DispatchStatus = CardDispatchStatus.Idle;
            card.LastDispatchSummary = "Subagent finished without follow-up.";
            card.UpdatedAt = now;
            session.Store(card);
            cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
            if (ActiveTurnId is null && PendingTurnIds.Count == 0)
                MarkCompleted();
            return cascade;
        }

        if (ActiveTurnId is null)
        {
            ActiveTurnId = msg.FollowUpTurnId;
            Parked = false;
        }
        else if (ActiveTurnId != msg.FollowUpTurnId && !PendingTurnIds.Contains(msg.FollowUpTurnId))
        {
            PendingTurnIds.Add(msg.FollowUpTurnId);
        }

        card.DispatchStatus = CardDispatchStatus.Running;
        card.ActiveDispatchTurnId = ActiveTurnId;
        card.LastDispatchSummary = $"Processing subagent result ({CurrentAgentId ?? card.Assignee?.DisplayName ?? "agent"})";
        card.UpdatedAt = now;
        session.Store(card);

        cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
        cascade.Add(new CardStallTimeout(Id, msg.FollowUpTurnId));
        return cascade;
    }

    public async Task<OutgoingMessages> StartOrHandleAsync(
        CardAgentMentionQueued msg,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var cascade = new OutgoingMessages();
        var isNew = Id == Guid.Empty;
        if (isNew)
        {
            Id = msg.CardId;
            StartedAt = clock.GetUtcNow();
        }

        var card = await session.LoadAsync<WorkCard>(Id, ct);
        if (card is null)
        {
            MarkCompleted();
            return cascade;
        }

        if (isNew)
        {
            OrgId = card.OrgId;
            BoardId = card.BoardId;
            RoomId = card.LinkedRoomId ?? Guid.Empty;
            LinkedThreadId ??= card.LinkedThreadId;
            if (Guid.TryParse(card.CreatedById, out var creatorId))
                TriggerPersonId = creatorId;
            else if (await session.LoadAsync<WorkBoard>(card.BoardId, ct) is { } board
                     && Guid.TryParse(board.CreatedById, out var boardCreatorId))
                TriggerPersonId = boardCreatorId;
        }

        var now = clock.GetUtcNow();
        if (ActiveTurnId is null)
        {
            ActiveTurnId = msg.TurnId;
            Parked = false;
            CurrentAgentId = msg.AgentId;
        }
        else if (ActiveTurnId != msg.TurnId && !PendingTurnIds.Contains(msg.TurnId))
        {
            PendingTurnIds.Add(msg.TurnId);
        }

        card.DispatchStatus = CardDispatchStatus.Running;
        card.ActiveDispatchTurnId = ActiveTurnId;
        card.LastDispatchSummary = $"Handed off from @{msg.FromAgentId} to @{msg.AgentId}";
        card.UpdatedAt = now;
        session.Store(card);

        cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
        cascade.Add(new CardStallTimeout(Id, msg.TurnId));
        return cascade;
    }

    public async Task<OutgoingMessages> HandleAsync(
        CardTurnParked msg,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var cascade = new OutgoingMessages();
        if (ActiveTurnId != msg.TurnId)
            return cascade;

        var card = await session.LoadAsync<WorkCard>(Id, ct);
        if (card is null)
        {
            MarkCompleted();
            return cascade;
        }

        Parked = true;
        card.DispatchStatus = CardDispatchStatus.WaitingApproval;
        card.LastDispatchSummary = "Waiting for approval.";
        card.UpdatedAt = clock.GetUtcNow();
        session.Store(card);
        cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
        return cascade;
    }

    public async Task<OutgoingMessages> HandleAsync(
        CardTurnResumed msg,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var cascade = new OutgoingMessages();
        if (ActiveTurnId != msg.TurnId)
            return cascade;

        Parked = false;
        var card = await session.LoadAsync<WorkCard>(Id, ct);
        if (card is null)
        {
            MarkCompleted();
            return cascade;
        }

        card.DispatchStatus = CardDispatchStatus.Running;
        card.LastDispatchSummary = "Resumed after approval.";
        card.UpdatedAt = clock.GetUtcNow();
        session.Store(card);
        cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
        cascade.Add(new CardStallTimeout(Id, msg.TurnId));
        return cascade;
    }

    public async Task<OutgoingMessages> HandleAsync(
        CardTurnEnded msg,
        IDocumentSession session,
        ThreadActivityReader activityReader,
        TimeProvider clock,
        CancellationToken ct)
    {
        var cascade = new OutgoingMessages();
        if (ActiveTurnId != msg.TurnId)
        {
            PendingTurnIds.Remove(msg.TurnId);
            return cascade;
        }

        var finishedAgent = CurrentAgentId;
        ActiveTurnId = null;
        Parked = false;

        var card = await session.LoadAsync<WorkCard>(Id, ct);
        var board = card is null ? null : await session.LoadAsync<WorkBoard>(card.BoardId, ct);
        var now = clock.GetUtcNow();

        if (card is null || board is null || board.Archived)
        {
            PendingTurnIds.Clear();
            MarkCompleted();
            return cascade;
        }

        card.ActiveDispatchTurnId = null;

        if (msg.Ending == JobEndings.Failed)
        {
            var turn = await session.LoadAsync<TurnRecord>(msg.TurnId, ct);
            PendingTurnIds.Clear();
            card.DispatchStatus = CardDispatchStatus.Failed;
            card.LastDispatchSummary = SpendCapMessages.IsSpendCapReason(turn?.FailureReason)
                ? SpendCapMessages.StripPrefix(turn!.FailureReason!)
                : "Agent turn failed.";
            card.UpdatedAt = now;
            session.Store(card);
            MarkCompleted();
            cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
            return cascade;
        }

        if (card.Column is CardColumn.Done or CardColumn.Blocked or CardColumn.Backlog)
        {
            PendingTurnIds.Clear();
            card.DispatchStatus = CardDispatchStatus.Idle;
            card.LastDispatchSummary = $"Completed in {card.Column}.";
            card.UpdatedAt = now;
            session.Store(card);
            MarkCompleted();
            cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
            return cascade;
        }

        if (PendingTurnIds.Count > 0)
        {
            var nextTurnId = PendingTurnIds[0];
            PendingTurnIds.RemoveAt(0);
            ActiveTurnId = nextTurnId;
            card.DispatchStatus = CardDispatchStatus.Running;
            card.ActiveDispatchTurnId = nextTurnId;
            card.LastDispatchSummary = $"Continuing ({CurrentAgentId ?? card.Assignee?.DisplayName ?? "agent"})";
            card.UpdatedAt = now;
            session.Store(card);
            cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
            cascade.Add(new CardStallTimeout(Id, nextTurnId));
            return cascade;
        }

        var activeSubagents = await activityReader.CountActiveForCardAsync(Id, ct);
        if (activeSubagents > 0)
        {
            var waitId = Guid.NewGuid();
            WaitingForSubagents = true;
            SubagentWaitId = waitId;
            card.DispatchStatus = CardDispatchStatus.WaitingSubagents;
            card.LastDispatchSummary = $"Waiting on {activeSubagents} subagent(s)...";
            card.UpdatedAt = now;
            session.Store(card);
            cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
            cascade.Add(new CardSubagentWaitTimeout(Id, waitId));
            return cascade;
        }

        // Optional QA / Reviewer handoff when moved to InReview
        if (card.Column == CardColumn.InReview
            && board.AutoDispatch
            && !string.IsNullOrWhiteSpace(board.ReviewerAgentId)
            && !string.Equals(board.ReviewerAgentId, finishedAgent, StringComparison.Ordinal))
        {
            if (HandoffCount >= board.MaxHandoffsPerCard)
            {
                MoveBlocked(card, "Auto-dispatch handoff limit reached — needs human review.", now);
                session.Store(card);
                MarkCompleted();
                cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardMoved, card.Id));
                return cascade;
            }

            HandoffCount++;
            card.DispatchStatus = CardDispatchStatus.Queued;
            card.LastDispatchSummary = "Handing off to reviewer.";
            card.UpdatedAt = now;
            session.Store(card);
            cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
            cascade.Add(new DispatchCard(Id, BoardId, TriggerPersonId, Manual: false));
            return cascade;
        }

        // Builder bounce-back when QA moves card back to Ready and assigns another agent
        if (card.Column == CardColumn.Ready
            && board.AutoDispatch
            && card.Assignee is { Kind: AssigneeKind.Agent } nextAssignee
            && !string.Equals(nextAssignee.Id, finishedAgent, StringComparison.Ordinal))
        {
            if (HandoffCount >= board.MaxHandoffsPerCard)
            {
                MoveBlocked(card, "Auto-dispatch handoff limit reached — needs human review.", now);
                session.Store(card);
                MarkCompleted();
                cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardMoved, card.Id));
                return cascade;
            }

            HandoffCount++;
            card.DispatchStatus = CardDispatchStatus.Queued;
            card.LastDispatchSummary = $"Handing off to {nextAssignee.DisplayName}.";
            card.UpdatedAt = now;
            session.Store(card);
            cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
            cascade.Add(new DispatchCard(Id, BoardId, TriggerPersonId, Manual: false));
            return cascade;
        }

        card.DispatchStatus = CardDispatchStatus.Idle;
        card.LastDispatchSummary = "Turn finished.";
        card.UpdatedAt = now;
        session.Store(card);
        MarkCompleted();
        cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
        return cascade;
    }

    public async Task<OutgoingMessages> HandleAsync(
        CardManuallyMoved msg,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var cascade = new OutgoingMessages();
        if (!Enum.TryParse<CardColumn>(msg.NewColumn, ignoreCase: true, out var col)
            || col is not (CardColumn.Done or CardColumn.Backlog or CardColumn.Blocked))
        {
            return cascade;
        }

        ActiveTurnId = null;
        Parked = false;
        WaitingForSubagents = false;
        SubagentWaitId = null;
        PendingRetryAttemptId = null;
        var card = await session.LoadAsync<WorkCard>(Id, ct);
        if (card is not null)
        {
            card.ActiveDispatchTurnId = null;
            card.DispatchStatus = CardDispatchStatus.Idle;
            card.LastDispatchSummary = $"Cancelled (moved to {col}).";
            card.UpdatedAt = clock.GetUtcNow();
            session.Store(card);
            cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
        }

        MarkCompleted();
        return cascade;
    }

    public void Handle(CardDeleted msg)
    {
        ActiveTurnId = null;
        Parked = false;
        WaitingForSubagents = false;
        SubagentWaitId = null;
        PendingRetryAttemptId = null;
        MarkCompleted();
    }

    public async Task<OutgoingMessages> HandleAsync(
        CardStallTimeout msg,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var cascade = new OutgoingMessages();
        if (ActiveTurnId != msg.TurnId || Parked)
            return cascade;

        ActiveTurnId = null;
        Parked = false;
        PendingRetryAttemptId = null;
        var card = await session.LoadAsync<WorkCard>(Id, ct);
        if (card is not null)
        {
            MoveBlocked(card, "Auto-dispatch timed out after 30 minutes.", clock.GetUtcNow());
            card.DispatchStatus = CardDispatchStatus.Failed;
            session.Store(card);
            cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardMoved, card.Id));
        }

        MarkCompleted();
        return cascade;
    }

    public async Task<OutgoingMessages> HandleAsync(
        CardSubagentWaitTimeout msg,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var cascade = new OutgoingMessages();
        if (!WaitingForSubagents || SubagentWaitId != msg.WaitId)
            return cascade;

        WaitingForSubagents = false;
        SubagentWaitId = null;
        var card = await session.LoadAsync<WorkCard>(Id, ct);
        if (card is not null)
        {
            MoveBlocked(card, "Subagent timed out after 30 minutes.", clock.GetUtcNow());
            card.DispatchStatus = CardDispatchStatus.Failed;
            session.Store(card);
            cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardMoved, card.Id));
        }

        MarkCompleted();
        return cascade;
    }

    public Task<OutgoingMessages> HandleAsync(
        CardDispatchRetryTimeout msg,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct,
        ISpendCapEnforcer? spendCaps = null)
    {
        if (PendingRetryAttemptId != msg.AttemptId)
            return Task.FromResult(new OutgoingMessages());

        PendingRetryAttemptId = null;
        return ExecuteDispatchAsync(
            this,
            new DispatchCard(msg.CardId, msg.BoardId, msg.TriggerPersonId, msg.Manual),
            session,
            clock,
            ct,
            spendCaps);
    }

    public static void NotFound(CardTurnParked msg) { }
    public static void NotFound(CardTurnResumed msg) { }
    public static void NotFound(CardTurnEnded msg) { }
    public static void NotFound(CardManuallyMoved msg) { }
    public static void NotFound(CardDeleted msg) { }
    public static void NotFound(CardSubagentCompleted msg) { }
    public static void NotFound(CardSubagentWaitTimeout msg) { }

    private static async Task<OutgoingMessages> ExecuteDispatchAsync(
        CardWorkflowSaga saga,
        DispatchCard cmd,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct,
        ISpendCapEnforcer? spendCaps = null)
    {
        var cascade = new OutgoingMessages();
        if (saga.ActiveTurnId is not null)
            return cascade;

        var card = await session.LoadAsync<WorkCard>(cmd.CardId, ct);
        var board = card is null ? null : await session.LoadAsync<WorkBoard>(card.BoardId, ct);
        if (card is null || board is null || board.Archived || card.Column == CardColumn.Done)
        {
            saga.MarkCompleted();
            return cascade;
        }

        if (!cmd.Manual && !board.AutoDispatch)
            return cascade;

        var now = clock.GetUtcNow();
        string? targetAgentId;
        var isCoordinatorTriage = false;

        if (card.Column == CardColumn.InReview && !cmd.Manual)
        {
            if (string.IsNullOrWhiteSpace(board.ReviewerAgentId)
                || string.Equals(board.ReviewerAgentId, saga.CurrentAgentId, StringComparison.Ordinal))
            {
                return cascade;
            }
            targetAgentId = board.ReviewerAgentId;
        }
        else if (cmd.Manual || card.Column == CardColumn.Ready)
        {
            if (card.Assignee is { Kind: AssigneeKind.Agent } assignee)
            {
                targetAgentId = assignee.Id;
            }
            else if (!string.IsNullOrWhiteSpace(board.CoordinatorAgentId))
            {
                targetAgentId = board.CoordinatorAgentId;
                isCoordinatorTriage = true;
            }
            else
            {
                return cascade;
            }
        }
        else
        {
            return cascade;
        }

        var agent = await session.LoadAsync<AgentDefinition>(targetAgentId, ct);
        if (!AgentRules.CanRun(agent, board.OrgId))
        {
            card.DispatchStatus = CardDispatchStatus.Failed;
            card.LastDispatchSummary = $"Agent '{targetAgentId}' is unavailable.";
            card.UpdatedAt = now;
            session.Store(card);
            saga.MarkCompleted();
            cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
            return cascade;
        }

        var triggerPersonId = cmd.TriggerPersonId != Guid.Empty
            ? cmd.TriggerPersonId
            : (saga.TriggerPersonId != Guid.Empty
                ? saga.TriggerPersonId
                : (Guid.TryParse(board.CreatedById, out var creatorId) ? creatorId : Guid.Empty));

        if (spendCaps is not null && agent!.Runtime == AgentRuntimeKind.Native)
        {
            var chain = agent.Chain.Select(c => (c.Provider, c.Model)).ToList();
            var (allowedEntry, verdict) = await spendCaps.FindFirstAllowedChainEntryAsync(
                board.OrgId, triggerPersonId != Guid.Empty ? triggerPersonId : null, chain, ct: ct);
            if (allowedEntry is null && verdict.Blocked)
            {
                card.DispatchStatus = CardDispatchStatus.Failed;
                card.ActiveDispatchTurnId = null;
                card.LastDispatchSummary = verdict.UserMessage;
                card.UpdatedAt = now;
                saga.ActiveTurnId = null;
                saga.PendingTurnIds.Clear();
                saga.WaitingForSubagents = false;
                saga.SubagentWaitId = null;
                saga.PendingRetryAttemptId = null;
                session.Store(card);
                saga.MarkCompleted();
                cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
                return cascade;
            }
        }

        // Board-wide concurrency gate: requeue with short delay when at capacity.
        // Note: per-card partitioning serializes one card's saga, but two different cards dispatching
        // simultaneously can still race on this soft count and exceed MaxConcurrentDispatches by the concurrent batch.
        var runningCount = await session.Query<WorkCard>()
            .CountAsync(c => c.BoardId == board.Id
                && c.DispatchStatus == CardDispatchStatus.Running
                && c.Id != card.Id, ct);
        if (runningCount >= Math.Max(1, board.MaxConcurrentDispatches))
        {
            var retryTriggerPersonId = cmd.TriggerPersonId != Guid.Empty
                ? cmd.TriggerPersonId
                : (saga.TriggerPersonId != Guid.Empty
                    ? saga.TriggerPersonId
                    : (Guid.TryParse(board.CreatedById, out var retryCreatorId) ? retryCreatorId : Guid.Empty));
            var attemptId = Guid.NewGuid();
            saga.OrgId = board.OrgId;
            saga.BoardId = board.Id;
            saga.TriggerPersonId = retryTriggerPersonId;
            saga.PendingRetryAttemptId = attemptId;
            card.DispatchStatus = CardDispatchStatus.Queued;
            card.LastDispatchSummary = $"Queued (board concurrency {runningCount}/{board.MaxConcurrentDispatches}).";
            card.UpdatedAt = now;
            session.Store(card);
            cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
            cascade.Add(new CardDispatchRetryTimeout(card.Id, board.Id, retryTriggerPersonId, cmd.Manual, attemptId));
            return cascade;
        }

        // Assign reviewer if transitioning into InReview QA dispatch.
        if (card.Column == CardColumn.InReview
            && !string.Equals(card.Assignee?.Id, agent.Id, StringComparison.Ordinal))
        {
            BoardStore.ApplyAssign(
                card,
                new CardAssignee(AssigneeKind.Agent, agent.Id, agent.DisplayName),
                CardActor.Agent(agent.Id, agent.DisplayName),
                now);
        }

        var room = await ResolveOrCreateRoomAsync(session, board, agent, triggerPersonId, now, ct);
        if (room is null)
        {
            card.DispatchStatus = CardDispatchStatus.Failed;
            card.LastDispatchSummary = "No valid room available for dispatch.";
            card.UpdatedAt = now;
            session.Store(card);
            saga.MarkCompleted();
            cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
            return cascade;
        }

        var (threadId, existingThread) = await ResolveLinkedThreadAsync(session, card, room, ct);
        PinWorkspaceKey(card, room, agent.Id, triggerPersonId);
        var moved = false;
        if (card.Column == CardColumn.Ready && !isCoordinatorTriage)
        {
            BoardStore.ApplyMove(
                card,
                CardColumn.InProgress,
                position: null,
                reason: $"Dispatched to {agent.DisplayName}",
                CardActor.Agent(agent.Id, agent.DisplayName),
                now);
            moved = true;
        }

        var isReviewHandoff = card.Column == CardColumn.InReview;
        var messageId = Guid.NewGuid();
        var turnId = TurnIds.ForTrigger(messageId, agent.Id).Value;
        var recentComments = card.CommentCount > 0
            ? await BoardStore.LoadRecentCommentsForCardAsync(session, card.Id, existingThread ? 3 : 5, ct)
            : [];
        var promptText = existingThread
            ? BuildResumePrompt(board, card, recentComments, isReviewHandoff, isCoordinatorTriage)
            : BuildDispatchPrompt(board, card, recentComments, isReviewHandoff, isCoordinatorTriage);
        var posted = new MessagePosted(
            messageId,
            threadId,
            room.Id,
            board.OrgId,
            AuthorKind.Person,
            triggerPersonId.ToString(),
            promptText,
            Scope.Room(new RoomId(room.Id)).ToString(),
            now,
            TurnId: null,
            BoardCardId: card.Id);
        var queued = new TurnQueued(turnId, agent.Id, messageId, TurnMode.Required);

        if (existingThread)
        {
            var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
            if (stream.Aggregate is not { Closed: false })
            {
                card.DispatchStatus = CardDispatchStatus.Failed;
                card.LastDispatchSummary = "Linked conversation thread is closed.";
                card.UpdatedAt = now;
                session.Store(card);
                saga.MarkCompleted();
                cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
                return cascade;
            }
            stream.AppendMany(posted, queued);
        }
        else
        {
            var title = $"Card #{card.Number}: {card.Title}";
            if (title.Length > 120) title = title[..117] + "...";
            session.Events.StartStream<ConversationThread>(
                threadId,
                new ThreadStarted(threadId, room.Id, room.OrgId, title, triggerPersonId),
                posted,
                queued);
        }

        card.LinkedRoomId = room.Id;
        card.LinkedThreadId = threadId;
        card.DispatchStatus = CardDispatchStatus.Running;
        card.ActiveDispatchTurnId = turnId;
        card.DispatchedAt = now;
        card.LastDispatchSummary = $"Running ({agent.DisplayName})";
        card.UpdatedAt = now;
        session.Store(card);

        saga.OrgId = board.OrgId;
        saga.BoardId = board.Id;
        saga.RoomId = room.Id;
        saga.LinkedThreadId = threadId;
        saga.ActiveTurnId = turnId;
        saga.Parked = false;
        saga.CurrentAgentId = agent.Id;
        saga.TriggerPersonId = triggerPersonId;

        cascade.Add(new BroadcastMessage(messageId, threadId));
        cascade.Add(new RunTurn(threadId, messageId, agent.Id, TurnMode.Required, NamedPlainly: true));
        cascade.Add(new BoardChangedNotice(
            card.OrgId,
            card.BoardId,
            moved ? BoardChangeKinds.CardMoved : BoardChangeKinds.CardUpdated,
            card.Id));
        cascade.Add(new CardStallTimeout(card.Id, turnId));
        return cascade;
    }

    private static void MoveBlocked(WorkCard card, string reason, DateTimeOffset now)
    {
        card.Column = CardColumn.Blocked;
        card.BlockedReason = reason;
        card.ActiveDispatchTurnId = null;
        card.LastDispatchSummary = reason;
        card.UpdatedAt = now;
        card.RecordAudit("blocked", CardActor.Agent(card.Assignee?.Id ?? "system", card.Assignee?.DisplayName ?? "Workflow"), reason, now);
    }

    private static async Task<Room?> ResolveOrCreateRoomAsync(
        IDocumentSession session,
        WorkBoard board,
        AgentDefinition agent,
        Guid triggerPersonId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (triggerPersonId == Guid.Empty)
            return null;

        var triggerPerson = await session.LoadAsync<Person>(triggerPersonId, ct);
        if (triggerPerson is null || triggerPerson.OrgId != board.OrgId || triggerPerson.DisabledAt is not null)
            return null;

        if ((board.RoomId ?? board.WorkflowRoomId) is { } sharedRoomId)
        {
            var shared = await session.LoadAsync<Room>(sharedRoomId, ct);
            if (shared is null || shared.OrgId != board.OrgId || shared.Gone || shared.Archived)
                return null;
            if (!shared.People.Contains(triggerPersonId))
                return null;
            if (!shared.Agents.Contains(agent.Id))
            {
                shared.Agents.Add(agent.Id);
                session.Store(shared);
            }
            return shared;
        }

        var privateId = Room.PrivateRoomId(new PersonId(triggerPersonId), new AgentId(agent.Id));
        var existing = await session.LoadAsync<Room>(privateId, ct);
        if (existing is not null && !existing.Gone)
            return existing;

        var created = new Room
        {
            Id = privateId,
            OrgId = board.OrgId,
            Kind = RoomKind.Private,
            Name = agent.DisplayName,
            People = [triggerPersonId],
            Agents = [agent.Id],
            JoinedAt = new Dictionary<Guid, DateTimeOffset> { [triggerPersonId] = now },
        };
        session.Store(created);
        return created;
    }

    private static async Task<(Guid ThreadId, bool Exists)> ResolveLinkedThreadAsync(
        IDocumentSession session,
        WorkCard card,
        Room room,
        CancellationToken ct)
    {
        if (card.LinkedThreadId is { } existingId)
        {
            var existing = await session.LoadAsync<ConversationThread>(existingId, ct);
            if (existing is { Closed: false } && existing.RoomId == room.Id)
                return (existingId, true);
        }

        return (Guid.NewGuid(), false);
    }

    private static void PinWorkspaceKey(WorkCard card, Room room, string agentId, Guid triggerPersonId)
    {
        var defaultKey = room.Kind == RoomKind.Private
            ? WorkspaceKey.ForPerson(triggerPersonId, agentId)
            : WorkspaceKey.ForRoom(room.Id);

        if (!string.IsNullOrWhiteSpace(card.WorkspaceKey))
        {
            var compatible = room.Kind == RoomKind.Shared
                ? WorkspaceKey.RoomOf(card.WorkspaceKey) == room.Id
                : card.WorkspaceKey.StartsWith($"p-{triggerPersonId:N}-", StringComparison.Ordinal);
            if (compatible)
                return;
        }

        card.WorkspaceKey = defaultKey;
    }

    private static string BuildDispatchPrompt(
        WorkBoard board,
        WorkCard card,
        IReadOnlyList<WorkCardCommentRecord> recentComments,
        bool isReviewHandoff,
        bool isCoordinatorTriage)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Kanban Card Dispatched — **{board.Name}** (#{card.Number}: {card.Title})");
        sb.AppendLine($"BoardId: `{board.Id}` | CardId: `{card.Id}` | Column: `{card.Column}` | Priority: `{card.Priority}`");
        if (card.Labels.Count > 0)
            sb.AppendLine($"Labels: {string.Join(", ", card.Labels)}");
        if (!string.IsNullOrWhiteSpace(card.Description))
        {
            sb.AppendLine();
            sb.AppendLine("**Description:**");
            sb.AppendLine(card.Description);
        }
        if (card.AcceptanceCriteria.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("**Acceptance Criteria:**");
            foreach (var c in card.AcceptanceCriteria)
                sb.AppendLine($"- [{(c.Checked ? "x" : " ")}] {c.Text} (id: `{c.Id}`)");
        }
        if (recentComments.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("**Recent Comments:**");
            foreach (var comment in recentComments)
                sb.AppendLine($"- **{comment.AuthorName}**: {comment.Body}");
        }
        sb.AppendLine();
        AppendRoleInstructions(sb, isReviewHandoff, isCoordinatorTriage);
        return sb.ToString();
    }

    private static string BuildResumePrompt(
        WorkBoard board,
        WorkCard card,
        IReadOnlyList<WorkCardCommentRecord> recentComments,
        bool isReviewHandoff,
        bool isCoordinatorTriage)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Kanban Card Update — **{board.Name}** (#{card.Number}: {card.Title}) | Column: `{card.Column}`");
        if (recentComments.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("**Latest Comments:**");
            foreach (var comment in recentComments)
                sb.AppendLine($"- **{comment.AuthorName}**: {comment.Body}");
        }
        sb.AppendLine();
        AppendRoleInstructions(sb, isReviewHandoff, isCoordinatorTriage);
        return sb.ToString();
    }

    private static string BuildCommentPrompt(WorkCard card, string authorName, string body) =>
        $"New comment on Card #{card.Number} (**{card.Title}**) from **{authorName}**:\n\n> {body}\n\n" +
        "Please review this comment and update the card (`card_comment` / `card_update` / `card_move`) as needed.";

    private static void AppendRoleInstructions(StringBuilder sb, bool isReviewHandoff, bool isCoordinatorTriage)
    {
        if (isCoordinatorTriage)
        {
            sb.AppendLine("You are triaging this unassigned `Ready` card as the board coordinator. Inspect the card, refine acceptance criteria if helpful, and use `card_assign` to assign it to the right agent (or handle it directly and move it when complete).");
        }
        else if (isReviewHandoff)
        {
            sb.AppendLine("This card is in `InReview` for QA verification. You are running inside the card's pinned workspace, so `/workspace` files and local servers are directly accessible. Verify the work, record your findings with `card_comment`, and move the card to `Done` (or back to `Ready` with feedback if fixes are needed).");
        }
        else
        {
            sb.AppendLine("Please execute this card. Use `card_comment` / `card_update` to record progress, and use `card_move` to move the card to `InReview` (or `Done` / `Blocked` with a reason) when finished.");
        }
    }
}
