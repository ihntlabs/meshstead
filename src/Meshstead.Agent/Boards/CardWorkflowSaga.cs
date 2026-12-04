using System.Text;
using Marten;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine;
using Wolverine.Marten;

namespace Meshstead.Agent.Boards;

/// <summary>
/// Durable Wolverine saga orchestrating a Kanban card's autonomous execution lifecycle:
/// single-flight turn dispatch on <c>Ready</c> (or manual trigger), board-wide concurrency gating,
/// optional <c>InReview</c> QA handoff, handoff-cap circuit breaking, mid-flight manual cancellation,
/// and a 30-minute stall watchdog.
/// </summary>
public sealed class CardWorkflowSaga : Saga
{
    private static readonly TimeSpan ConcurrencyRetryDelay = TimeSpan.FromSeconds(15);

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid BoardId { get; set; }
    public Guid RoomId { get; set; }
    public Guid? LinkedThreadId { get; set; }
    public Guid? ActiveTurnId { get; set; }
    public string? CurrentAgentId { get; set; }
    public Guid TriggerPersonId { get; set; }
    public int HandoffCount { get; set; }
    public DateTimeOffset StartedAt { get; set; }

    public async Task<OutgoingMessages> StartOrHandleAsync(
        DispatchCard cmd,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var isNew = Id == Guid.Empty;
        if (isNew)
        {
            Id = cmd.CardId;
            BoardId = cmd.BoardId;
            TriggerPersonId = cmd.TriggerPersonId;
            StartedAt = clock.GetUtcNow();
        }

        var cascade = await ExecuteDispatchAsync(this, cmd, session, clock, ct);
        if (isNew && ActiveTurnId is null && !IsCompleted())
        {
            // Deferred (e.g. concurrency cap) or not eligible; if not queued/running, don't persist an empty saga.
            var card = await session.LoadAsync<WorkCard>(cmd.CardId, ct);
            if (card is not { DispatchStatus: CardDispatchStatus.Queued or CardDispatchStatus.Running })
                MarkCompleted();
        }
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
            return cascade;

        card.DispatchStatus = CardDispatchStatus.WaitingApproval;
        card.LastDispatchSummary = "Waiting for approval.";
        card.UpdatedAt = clock.GetUtcNow();
        session.Store(card);
        cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
        return cascade;
    }

    public async Task<OutgoingMessages> HandleAsync(
        CardTurnEnded msg,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var cascade = new OutgoingMessages();
        if (ActiveTurnId != msg.TurnId)
            return cascade;

        var finishedAgent = CurrentAgentId;
        ActiveTurnId = null;

        var card = await session.LoadAsync<WorkCard>(Id, ct);
        var board = card is null ? null : await session.LoadAsync<WorkBoard>(card.BoardId, ct);
        var now = clock.GetUtcNow();

        if (card is null || board is null || board.Archived)
        {
            MarkCompleted();
            return cascade;
        }

        card.ActiveDispatchTurnId = null;

        if (msg.Ending == JobEndings.Failed)
        {
            card.DispatchStatus = CardDispatchStatus.Failed;
            card.LastDispatchSummary = "Agent turn failed.";
            card.UpdatedAt = now;
            session.Store(card);
            MarkCompleted();
            cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
            return cascade;
        }

        if (card.Column is CardColumn.Done or CardColumn.Blocked or CardColumn.Backlog)
        {
            card.DispatchStatus = CardDispatchStatus.Idle;
            card.LastDispatchSummary = $"Completed in {card.Column}.";
            card.UpdatedAt = now;
            session.Store(card);
            MarkCompleted();
            cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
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

    public async Task<OutgoingMessages> HandleAsync(
        CardStallTimeout msg,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var cascade = new OutgoingMessages();
        if (ActiveTurnId != msg.TurnId)
            return cascade;

        ActiveTurnId = null;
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

    public static void NotFound(CardTurnParked msg) { }
    public static void NotFound(CardTurnEnded msg) { }
    public static void NotFound(CardManuallyMoved msg) { }
    public static void NotFound(CardStallTimeout msg) { }

    private static async Task<OutgoingMessages> ExecuteDispatchAsync(
        CardWorkflowSaga saga,
        DispatchCard cmd,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct)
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
            if (card.Assignee is not { Kind: AssigneeKind.Agent } assignee)
                return cascade;
            targetAgentId = assignee.Id;
        }
        else
        {
            return cascade;
        }

        var agent = await session.LoadAsync<AgentDefinition>(targetAgentId, ct);
        if (agent is null || agent.OrgId != board.OrgId)
        {
            card.DispatchStatus = CardDispatchStatus.Failed;
            card.LastDispatchSummary = $"Agent '{targetAgentId}' is unavailable.";
            card.UpdatedAt = now;
            session.Store(card);
            saga.MarkCompleted();
            cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
            return cascade;
        }

        // Board-wide concurrency gate: requeue with short delay when at capacity.
        var runningCount = await session.Query<WorkCard>()
            .CountAsync(c => c.BoardId == board.Id
                && c.DispatchStatus == CardDispatchStatus.Running
                && c.Id != card.Id, ct);
        if (runningCount >= Math.Max(1, board.MaxConcurrentDispatches))
        {
            card.DispatchStatus = CardDispatchStatus.Queued;
            card.LastDispatchSummary = $"Queued (board concurrency {runningCount}/{board.MaxConcurrentDispatches}).";
            card.UpdatedAt = now;
            session.Store(card);
            cascade.Add(new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id));
            cascade.Add(cmd.DelayedFor(ConcurrencyRetryDelay));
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

        var triggerPersonId = cmd.TriggerPersonId != Guid.Empty
            ? cmd.TriggerPersonId
            : (saga.TriggerPersonId != Guid.Empty
                ? saga.TriggerPersonId
                : (Guid.TryParse(board.CreatedById, out var creatorId) ? creatorId : Guid.Empty));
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
        var moved = false;
        if (card.Column == CardColumn.Ready)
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

        var messageId = Guid.NewGuid();
        var turnId = TurnIds.ForTrigger(messageId, agent.Id).Value;
        var promptText = BuildDispatchPrompt(board, card);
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
            session.Events.Append(threadId, posted, queued);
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
        if (board.RoomId is { } sharedRoomId)
        {
            var shared = await session.LoadAsync<Room>(sharedRoomId, ct);
            if (shared is null || shared.OrgId != board.OrgId || shared.Gone || shared.Archived)
                return null;
            var changed = false;
            if (triggerPersonId != Guid.Empty && !shared.People.Contains(triggerPersonId))
            {
                shared.People.Add(triggerPersonId);
                shared.JoinedAt[triggerPersonId] = now;
                changed = true;
            }
            if (!shared.Agents.Contains(agent.Id))
            {
                shared.Agents.Add(agent.Id);
                changed = true;
            }
            if (changed) session.Store(shared);
            return shared;
        }

        if (triggerPersonId == Guid.Empty)
            return null;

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
            var existing = await session.Events.AggregateStreamAsync<ConversationThread>(existingId, token: ct);
            if (existing is { Closed: false } && existing.RoomId == room.Id)
                return (existingId, true);
        }

        return (Guid.NewGuid(), false);
    }

    private static string BuildDispatchPrompt(WorkBoard board, WorkCard card)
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
        if (card.Comments.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("**Recent Comments:**");
            foreach (var comment in card.Comments.TakeLast(5))
                sb.AppendLine($"- **{comment.AuthorName}**: {comment.Body}");
        }
        sb.AppendLine();
        sb.AppendLine("Please execute this card. Use `card_comment` / `card_update` to record progress, and use `card_move` to move the card to `InReview` (or `Done` / `Blocked` with a reason) when finished.");
        return sb.ToString();
    }
}
