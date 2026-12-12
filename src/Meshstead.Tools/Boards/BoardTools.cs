using System.Globalization;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Delivery;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Subagents;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;

namespace Meshstead.Tools.Boards;

internal static class BoardToolSupport
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public static async Task<CardActor> ActorAsync(TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var session = services.GetRequiredService<IDocumentSession>();
        var agent = await session.LoadAsync<AgentDefinition>(ctx.Agent.Value, ct);
        return CardActor.Agent(ctx.Agent.Value, agent?.DisplayName ?? ctx.Agent.Value);
    }

    public static async Task NotifyChangeAsync(
        IServiceProvider services,
        Guid orgId,
        Guid boardId,
        string kind,
        Guid? cardId,
        CancellationToken ct)
    {
        if (services.GetService<IBoardChangeNotifier>() is { } notifier)
            await notifier.BoardChangedAsync(orgId, boardId, kind, cardId, ct);
    }

    public static async Task PublishDispatchIfEligibleAsync(
        IServiceProvider services,
        WorkBoard board,
        WorkCard card,
        TurnContext ctx)
    {
        // Don't self-cancel or self-dispatch when the card's own active saga turn moves/updates it;
        // CardTurnEnded will cleanly complete or hand off once the turn finishes.
        if (Initiators.BoardCardOf(ctx.InitiatedBy) == card.Id)
            return;

        if (services.GetService<IMessageBus>() is not { } bus)
            return;

        if (card.Column is CardColumn.Done or CardColumn.Backlog or CardColumn.Blocked)
        {
            await bus.PublishAsync(new CardManuallyMoved(card.Id, card.Column.ToString()));
            return;
        }

        if (!board.AutoDispatch)
            return;

        if ((card.Column == CardColumn.Ready && (card.Assignee?.Kind == AssigneeKind.Agent || !string.IsNullOrWhiteSpace(board.CoordinatorAgentId)))
            || (card.Column == CardColumn.InReview && !string.IsNullOrWhiteSpace(board.ReviewerAgentId)))
        {
            await bus.PublishAsync(new DispatchCard(card.Id, board.Id, ctx.Speaker.Value, Manual: false));
        }
    }

    public static async Task PublishHumanAssignedDeliveryAsync(
        IServiceProvider services,
        WorkBoard board,
        WorkCard card,
        CardActor actor,
        DateTimeOffset now)
    {
        if (!BoardStore.TryParsePersonAssignee(card.Assignee, out var recipientPersonId))
            return;
        if (services.GetService<IMessageBus>() is not { } bus)
            return;

        await bus.PublishAsync(new RequestBoardCardDelivery(
            card.OrgId,
            board.Id,
            card.Id,
            recipientPersonId,
            actor.Id,
            actor.DisplayName,
            DeliveryKind.BoardCardAssigned,
            $"board-assign:{card.Id:N}:{now.ToUnixTimeMilliseconds()}:{recipientPersonId:N}",
            card.Title,
            card.Number,
            $"{board.Name}: {card.Title}"));
    }

    public static async Task PublishHumanCommentDeliveriesAsync(
        IServiceProvider services,
        IDocumentSession session,
        WorkBoard board,
        WorkCard card,
        CardComment comment,
        CardActor actor,
        CancellationToken ct)
    {
        if (services.GetService<IMessageBus>() is not { } bus)
            return;

        var recipients = new HashSet<Guid>();
        if (BoardStore.TryParsePersonAssignee(card.Assignee, out var assigneePersonId))
            recipients.Add(assigneePersonId);

        var orgPeople = await session.Query<Person>()
            .Where(p => p.OrgId == card.OrgId && p.DisabledAt == null)
            .ToListAsync(ct);
        foreach (var mentionedPid in BoardStore.FindMentionedPeople(comment.Body, orgPeople))
            recipients.Add(mentionedPid);

        foreach (var recipientPid in recipients)
        {
            await bus.PublishAsync(new RequestBoardCardDelivery(
                card.OrgId,
                board.Id,
                card.Id,
                recipientPid,
                actor.Id,
                actor.DisplayName,
                DeliveryKind.BoardCardCommented,
                $"board-comment:{card.Id:N}:{comment.Id:N}:{recipientPid:N}",
                card.Title,
                card.Number,
                comment.Body));
        }
    }

    public static async Task<string?> TryDispatchCardAsync(
        IServiceProvider services,
        WorkBoard board,
        WorkCard card,
        TurnContext ctx,
        CancellationToken ct)
    {
        if (Initiators.BoardCardOf(ctx.InitiatedBy) == card.Id)
            return "A card's own turn cannot dispatch itself.";
        if (card.Column == CardColumn.Done)
            return "Cannot dispatch a card that is already Done.";
        if (card.Assignee is not { Kind: AssigneeKind.Agent } && string.IsNullOrWhiteSpace(board.CoordinatorAgentId))
            return "Assign the card to an agent before dispatching.";
        if (card.DispatchStatus == CardDispatchStatus.Running && card.ActiveDispatchTurnId is not null)
            return "This card is already running.";
        if (services.GetService<IMessageBus>() is not { } bus)
            return "Card dispatch is unavailable because the message bus is not configured.";

        var targetName = card.Assignee is { Kind: AssigneeKind.Agent } a
            ? a.DisplayName
            : board.CoordinatorAgentId ?? "agent";
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        card.DispatchStatus = CardDispatchStatus.Queued;
        card.LastDispatchSummary = $"Queued for {targetName}";
        card.UpdatedAt = now;

        var session = services.GetRequiredService<IDocumentSession>();
        session.Store(card);

        var notice = new BoardChangedNotice(card.OrgId, board.Id, BoardChangeKinds.CardUpdated, card.Id);
        var dispatch = new DispatchCard(card.Id, board.Id, ctx.Speaker.Value, Manual: true);
        var outboxEnrolled = false;
        if (services.GetService<IServiceScopeFactory>() is { } scopeFactory)
        {
            await using var outboxScope = scopeFactory.CreateAsyncScope();
            if (outboxScope.ServiceProvider.GetService<Wolverine.Marten.IMartenOutbox>() is { } outbox)
            {
                outbox.Enroll(session);
                await outbox.PublishAsync(notice);
                await outbox.PublishAsync(dispatch);
                await session.SaveChangesAsync(ct);
                outboxEnrolled = true;
            }
        }

        if (!outboxEnrolled)
        {
            await session.SaveChangesAsync(ct);
            await NotifyChangeAsync(services, card.OrgId, board.Id, BoardChangeKinds.CardUpdated, card.Id, ct);
            await bus.PublishAsync(dispatch);
        }
        return null;
    }

    public static Visibility VisibilityFor(WorkBoard board) => Visibility.Of(BoardStore.ScopeOf(board));

    public static bool TryParseObject(string json, out JsonElement root, out string error)
    {
        root = default;
        error = "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "The arguments were not a JSON object.";
                return false;
            }
            root = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            error = "The arguments were not valid JSON.";
            return false;
        }
    }

    public static bool TryReadOptionalString(JsonElement root, string prop, out string? value, out string error)
    {
        value = null;
        error = "";
        if (!root.TryGetProperty(prop, out var el) || el.ValueKind == JsonValueKind.Null) return true;
        if (el.ValueKind != JsonValueKind.String)
        {
            error = $"\"{prop}\" must be text.";
            return false;
        }
        var s = el.GetString()!.Trim();
        value = s.Length == 0 ? null : s;
        return true;
    }

    public static bool TryReadOptionalBool(JsonElement root, string prop, out bool value, out string error)
    {
        value = false;
        error = "";
        if (!root.TryGetProperty(prop, out var el) || el.ValueKind == JsonValueKind.Null) return true;
        if (el.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            error = $"\"{prop}\" must be a boolean.";
            return false;
        }
        value = el.GetBoolean();
        return true;
    }

    public static bool TryReadStringArray(JsonElement root, string prop, out IReadOnlyList<string>? values, out string error)
    {
        values = null;
        error = "";
        if (!root.TryGetProperty(prop, out var el) || el.ValueKind == JsonValueKind.Null) return true;
        if (el.ValueKind != JsonValueKind.Array)
        {
            error = $"\"{prop}\" must be an array of text.";
            return false;
        }
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                error = $"Every item in \"{prop}\" must be text.";
                return false;
            }
            list.Add(item.GetString()!);
        }
        values = list;
        return true;
    }

    public static string FormatCardSummary(WorkCard c)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"#{c.Number} [{c.Column}] ({c.Priority}) {c.Title} (id: {c.Id})");
        if (c.Assignee is { } a)
            sb.Append($" | assignee: {a.DisplayName} [{a.Kind.ToString().ToLowerInvariant()}:{a.Id}]");
        if (c.Labels.Count > 0)
            sb.Append(" | labels: ").Append(string.Join(", ", c.Labels));
        if (c.AcceptanceCriteria.Count > 0)
        {
            var done = c.AcceptanceCriteria.Count(x => x.Checked);
            sb.Append(CultureInfo.InvariantCulture, $" | criteria: {done}/{c.AcceptanceCriteria.Count}");
        }
        if (c.Column == CardColumn.Blocked && !string.IsNullOrWhiteSpace(c.BlockedReason))
            sb.Append(" | blocked: ").Append(c.BlockedReason);
        if (c.Comments.Count > 0)
            sb.Append(CultureInfo.InvariantCulture, $" | comments: {c.Comments.Count}");
        return sb.ToString();
    }

    public static string FormatCardDetails(WorkCard c, WorkBoard board)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Card #{c.Number} on “{board.Name}” (id: {c.Id})");
        sb.AppendLine($"Title: {c.Title}");
        sb.AppendLine($"Column: {c.Column} | Priority: {c.Priority}");
        sb.AppendLine(c.Assignee is { } a
            ? $"Assignee: {a.DisplayName} ({a.Kind.ToString().ToLowerInvariant()}: {a.Id})"
            : "Assignee: unassigned");
        if (c.Labels.Count > 0) sb.AppendLine($"Labels: {string.Join(", ", c.Labels)}");
        if (!string.IsNullOrWhiteSpace(c.BlockedReason)) sb.AppendLine($"Blocked reason: {c.BlockedReason}");
        if (!string.IsNullOrWhiteSpace(c.Description)) sb.AppendLine($"Description:\n{c.Description}");
        if (c.AcceptanceCriteria.Count > 0)
        {
            sb.AppendLine("Acceptance criteria:");
            for (var i = 0; i < c.AcceptanceCriteria.Count; i++)
            {
                var ac = c.AcceptanceCriteria[i];
                sb.AppendLine(CultureInfo.InvariantCulture, $"  {i + 1}. [{(ac.Checked ? 'x' : ' ')}] {ac.Text}");
            }
        }
        if (c.Comments.Count > 0)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Comments ({c.Comments.Count}):");
            foreach (var cm in c.Comments.TakeLast(10))
                sb.AppendLine($"  - [{cm.AuthorName} ({cm.AuthorKind})] {cm.Body}");
        }
        return sb.ToString().TrimEnd();
    }
}

public sealed class BoardListTool : ITool
{
    public const string Name = "board_list";

    private const string Schema =
        """
        {
          "type": "object",
          "properties": {
            "board": { "type": "string", "maxLength": 100, "description": "Optional board name or UUID." },
            "column": { "type": "string", "description": "Optional column filter: Backlog, Ready, InProgress, InReview, Blocked, Done." },
            "assignee": { "type": "string", "maxLength": 100, "description": "Optional assignee filter (agent id, person id, 'me', or 'unassigned')." },
            "label": { "type": "string", "maxLength": 40, "description": "Optional label filter." },
            "include_done": { "type": "boolean", "description": "Whether to include Done cards (default true)." }
          }
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "List visible Kanban boards and their cards, optionally filtered by board, column, assignee, or label.",
        Schema,
        ToolEffect.Read,
        BoardToolSupport.Timeout,
        Group: ToolGroups.Boards);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var fallbackVis = Visibility.Of(Scope.Room(ctx.Room));
        if (!BoardToolSupport.TryParseObject(call.ArgumentsJson, out var root, out var err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "board", out var boardRef, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "column", out var colRaw, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "assignee", out var assigneeFilter, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "label", out var labelFilter, out err))
            return ToolResult.Fail(err, fallbackVis);

        var includeDone = true;
        if (root.TryGetProperty("include_done", out var doneEl) && doneEl.ValueKind != JsonValueKind.Null)
        {
            if (doneEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return ToolResult.Fail("\"include_done\" must be true or false.", fallbackVis);
            includeDone = doneEl.GetBoolean();
        }

        CardColumn? colFilter = null;
        if (colRaw is not null)
        {
            if (!BoardStore.TryParseColumn(colRaw, out var parsedCol))
                return ToolResult.Fail("Invalid \"column\". Must be Backlog, Ready, InProgress, InReview, Blocked, or Done.", fallbackVis);
            colFilter = parsedCol;
        }

        var store = services.GetRequiredService<BoardStore>();
        var session = services.GetRequiredService<IDocumentSession>();
        IReadOnlyList<WorkBoard> boards;
        if (boardRef is not null)
        {
            var actor = await BoardToolSupport.ActorAsync(ctx, services, ct);
            var resolved = await store.ResolveBoardForTurnAsync(ctx, boardRef, autoCreateDefault: false, actor, DateTimeOffset.UtcNow, ct);
            if (!resolved.Ok) return ToolResult.Fail(resolved.Error!, fallbackVis);
            boards = [resolved.Value!];
        }
        else
        {
            boards = await store.VisibleBoardsForTurnAsync(ctx, ct);
        }

        if (boards.Count == 0)
            return ToolResult.Ok("No Kanban boards exist yet. Use card_create to start one.", fallbackVis);

        var vis = boards.Count == 1 ? BoardToolSupport.VisibilityFor(boards[0]) : fallbackVis;
        var boardIds = boards.Select(b => b.Id).ToArray();
        var cards = await session.Query<WorkCard>()
            .Where(c => c.OrgId == ctx.Org.Value && boardIds.Contains(c.BoardId))
            .ToListAsync(ct);

        IEnumerable<WorkCard> filtered = cards;
        if (!includeDone && colFilter != CardColumn.Done)
            filtered = filtered.Where(c => c.Column != CardColumn.Done);
        if (colFilter is { } cf)
            filtered = filtered.Where(c => c.Column == cf);
        if (labelFilter is not null)
            filtered = filtered.Where(c => c.Labels.Any(l => string.Equals(l, labelFilter, StringComparison.OrdinalIgnoreCase)));
        if (assigneeFilter is not null)
        {
            if (string.Equals(assigneeFilter, "unassigned", StringComparison.OrdinalIgnoreCase))
                filtered = filtered.Where(c => c.Assignee is null);
            else
            {
                var target = string.Equals(assigneeFilter, "me", StringComparison.OrdinalIgnoreCase)
                    ? ctx.Agent.Value
                    : assigneeFilter;
                filtered = filtered.Where(c => c.Assignee is not null &&
                    (string.Equals(c.Assignee.Id, target, StringComparison.OrdinalIgnoreCase)
                     || string.Equals(c.Assignee.DisplayName, target, StringComparison.OrdinalIgnoreCase)));
            }
        }

        var byBoard = filtered
            .OrderBy(c => c.Column)
            .ThenBy(c => c.Position)
            .ThenBy(c => c.Number)
            .ToLookup(c => c.BoardId);

        var sb = new StringBuilder();
        foreach (var b in boards)
        {
            if (sb.Length > 0) sb.AppendLine();
            var bCards = byBoard[b.Id].ToList();
            sb.AppendLine(CultureInfo.InvariantCulture, $"Board “{b.Name}” (id: {b.Id}, scope: {b.Scope}, {bCards.Count} card(s)):");
            if (bCards.Count == 0)
            {
                sb.AppendLine("  (no matching cards)");
                continue;
            }
            foreach (var c in bCards)
                sb.AppendLine("  - " + BoardToolSupport.FormatCardSummary(c));
        }

        return ToolResult.Ok(sb.ToString().TrimEnd(), vis);
    }
}

public sealed class CardCreateTool : ITool
{
    public const string Name = "card_create";

    private const string Schema =
        """
        {
          "type": "object",
          "properties": {
            "title": { "type": "string", "minLength": 1, "maxLength": 200 },
            "board": { "type": "string", "maxLength": 100, "description": "Optional board name or UUID (creates Main Board if none exist)." },
            "description": { "type": "string", "maxLength": 16000 },
            "column": { "type": "string", "description": "Backlog (default), Ready, InProgress, InReview, Blocked, or Done." },
            "priority": { "type": "string", "description": "Low, Medium (default), High, or Urgent." },
            "labels": { "type": "array", "maxItems": 20, "items": { "type": "string", "maxLength": 40 } },
            "acceptance_criteria": { "type": "array", "maxItems": 50, "items": { "type": "string", "maxLength": 500 } },
            "assignee": { "type": "string", "maxLength": 100, "description": "Optional agent id or person id/name." },
            "assignee_kind": { "type": "string", "description": "Optional 'agent' or 'person'." },
            "dispatch": { "type": "boolean", "description": "Set true to immediately queue the card for execution after creating it (defaults column to Ready)." }
          },
          "required": ["title"]
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Create a Kanban card with optional column, priority, labels, acceptance criteria, assignee, and dispatch flag (dispatch: true defaults column to Ready and immediately queues execution).",
        Schema,
        ToolEffect.Write,
        BoardToolSupport.Timeout,
        Group: ToolGroups.Boards);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var fallbackVis = Visibility.Of(Scope.Room(ctx.Room));
        if (!BoardToolSupport.TryParseObject(call.ArgumentsJson, out var root, out var err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "title", out var title, out err) || title is null)
            return ToolResult.Fail(err.Length > 0 ? err : "\"title\" is required.", fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "board", out var boardRef, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "description", out var description, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "column", out var colRaw, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "priority", out var prioRaw, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadStringArray(root, "labels", out var labels, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadStringArray(root, "acceptance_criteria", out var criteria, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "assignee", out var assigneeRaw, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "assignee_kind", out var assigneeKind, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalBool(root, "dispatch", out var dispatch, out err))
            return ToolResult.Fail(err, fallbackVis);

        var column = dispatch && colRaw is null ? CardColumn.Ready : CardColumn.Backlog;
        if (colRaw is not null && !BoardStore.TryParseColumn(colRaw, out column))
            return ToolResult.Fail("Invalid \"column\". Must be Backlog, Ready, InProgress, InReview, Blocked, or Done.", fallbackVis);

        var priority = CardPriority.Medium;
        if (prioRaw is not null && !BoardStore.TryParsePriority(prioRaw, out priority))
            return ToolResult.Fail("Invalid \"priority\". Must be Low, Medium, High, or Urgent.", fallbackVis);

        var store = services.GetRequiredService<BoardStore>();
        var clock = services.GetRequiredService<TimeProvider>();
        var now = clock.GetUtcNow();
        var actor = await BoardToolSupport.ActorAsync(ctx, services, ct);

        var boardRes = await store.ResolveBoardForTurnAsync(ctx, boardRef, autoCreateDefault: boardRef is null, actor, now, ct);
        if (!boardRes.Ok) return ToolResult.Fail(boardRes.Error!, fallbackVis);
        var board = boardRes.Value!;
        var vis = BoardToolSupport.VisibilityFor(board);

        var (assignee, assigneeErr) = await store.ResolveAssigneeAsync(ctx.Org.Value, assigneeRaw, assigneeKind, ct);
        if (assigneeErr is not null) return ToolResult.Fail(assigneeErr, vis);

        if (dispatch)
        {
            if (column == CardColumn.Done)
                return ToolResult.Fail("Cannot dispatch a card that is already Done.", vis);
            if (assignee is not { Kind: AssigneeKind.Agent } && string.IsNullOrWhiteSpace(board.CoordinatorAgentId))
                return ToolResult.Fail("Assign the card to an agent before dispatching.", vis);
        }

        var created = await store.CreateCardAsync(
            board.Id, title, description, column, priority, labels, criteria, assignee, actor, now, ctx.Thread.Value, ct);
        if (!created.Ok)
            return ToolResult.Fail(created.Error!, vis);

        await BoardToolSupport.NotifyChangeAsync(services, ctx.Org.Value, board.Id, BoardChangeKinds.CardCreated, created.Value!.Id, ct);
        await BoardToolSupport.PublishHumanAssignedDeliveryAsync(services, board, created.Value!, actor, now);
        if (dispatch)
        {
            var dispatchErr = await BoardToolSupport.TryDispatchCardAsync(services, board, created.Value!, ctx, ct);
            if (dispatchErr is not null)
                return ToolResult.Fail(dispatchErr, vis);
        }
        else
        {
            await BoardToolSupport.PublishDispatchIfEligibleAsync(services, board, created.Value!, ctx);
        }
        return ToolResult.Ok(BoardToolSupport.FormatCardDetails(created.Value!, board), vis);
    }
}

public sealed class CardUpdateTool : ITool
{
    public const string Name = "card_update";

    private const string Schema =
        """
        {
          "type": "object",
          "properties": {
            "card": { "type": "string", "description": "Card UUID or #number (e.g. '#1' or '1')." },
            "board": { "type": "string", "maxLength": 100, "description": "Optional board name or UUID to disambiguate #number." },
            "title": { "type": "string", "minLength": 1, "maxLength": 200 },
            "description": { "type": "string", "maxLength": 16000 },
            "priority": { "type": "string", "description": "Low, Medium, High, or Urgent." },
            "labels": { "type": "array", "maxItems": 20, "items": { "type": "string", "maxLength": 40 } },
            "acceptance_criteria": { "type": "array", "maxItems": 50, "items": { "type": "string", "maxLength": 500 } },
            "check_criteria": { "type": "array", "items": { "type": "string" }, "description": "1-based index, criterion id, or matching text to check." },
            "uncheck_criteria": { "type": "array", "items": { "type": "string" }, "description": "1-based index, criterion id, or matching text to uncheck." }
          },
          "required": ["card"]
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Update a Kanban card's title, description, priority, labels, or acceptance criteria.",
        Schema,
        ToolEffect.Write,
        BoardToolSupport.Timeout,
        Group: ToolGroups.Boards);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var fallbackVis = Visibility.Of(Scope.Room(ctx.Room));
        if (!BoardToolSupport.TryParseObject(call.ArgumentsJson, out var root, out var err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "card", out var cardRef, out err) || cardRef is null)
            return ToolResult.Fail(err.Length > 0 ? err : "\"card\" is required.", fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "board", out var boardRef, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "title", out var title, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "description", out var description, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "priority", out var prioRaw, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadStringArray(root, "labels", out var labels, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadStringArray(root, "acceptance_criteria", out var criteria, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadStringArray(root, "check_criteria", out var checkCriteria, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadStringArray(root, "uncheck_criteria", out var uncheckCriteria, out err))
            return ToolResult.Fail(err, fallbackVis);

        CardPriority? priority = null;
        if (prioRaw is not null)
        {
            if (!BoardStore.TryParsePriority(prioRaw, out var p))
                return ToolResult.Fail("Invalid \"priority\". Must be Low, Medium, High, or Urgent.", fallbackVis);
            priority = p;
        }

        var store = services.GetRequiredService<BoardStore>();
        var cardRes = await store.ResolveCardForTurnAsync(ctx, cardRef, boardRef, ct);
        if (!cardRes.Ok) return ToolResult.Fail(cardRes.Error!, fallbackVis);

        var session = services.GetRequiredService<IDocumentSession>();
        var board = (await session.LoadAsync<WorkBoard>(cardRes.Value!.BoardId, ct))!;
        var vis = BoardToolSupport.VisibilityFor(board);

        var actor = await BoardToolSupport.ActorAsync(ctx, services, ct);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var updated = await store.UpdateCardAsync(
            cardRes.Value.Id,
            new CardUpdateSpec(title, description, priority, labels, criteria, checkCriteria, uncheckCriteria),
            actor,
            now,
            ct);

        if (!updated.Ok)
            return ToolResult.Fail(updated.Error!, vis);

        await BoardToolSupport.NotifyChangeAsync(services, ctx.Org.Value, board.Id, BoardChangeKinds.CardUpdated, updated.Value!.Id, ct);
        return ToolResult.Ok(BoardToolSupport.FormatCardDetails(updated.Value!, board), vis);
    }
}

public sealed class CardMoveTool : ITool
{
    public const string Name = "card_move";

    private const string Schema =
        """
        {
          "type": "object",
          "properties": {
            "card": { "type": "string", "description": "Card UUID or #number." },
            "board": { "type": "string", "maxLength": 100, "description": "Optional board name or UUID." },
            "column": { "type": "string", "description": "Target column: Backlog, Ready, InProgress, InReview, Blocked, or Done." },
            "reason": { "type": "string", "maxLength": 500, "description": "Optional note or blocker reason (recorded when moving to Blocked)." },
            "position": { "type": "integer", "minimum": 0 }
          },
          "required": ["card", "column"]
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Move a Kanban card to another workflow column (Backlog, Ready, InProgress, InReview, Blocked, Done).",
        Schema,
        ToolEffect.Write,
        BoardToolSupport.Timeout,
        Group: ToolGroups.Boards);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var fallbackVis = Visibility.Of(Scope.Room(ctx.Room));
        if (!BoardToolSupport.TryParseObject(call.ArgumentsJson, out var root, out var err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "card", out var cardRef, out err) || cardRef is null)
            return ToolResult.Fail(err.Length > 0 ? err : "\"card\" is required.", fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "board", out var boardRef, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "column", out var colRaw, out err) || colRaw is null)
            return ToolResult.Fail(err.Length > 0 ? err : "\"column\" is required.", fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "reason", out var reason, out err))
            return ToolResult.Fail(err, fallbackVis);

        int? position = null;
        if (root.TryGetProperty("position", out var posEl) && posEl.ValueKind != JsonValueKind.Null)
        {
            if (posEl.ValueKind != JsonValueKind.Number || !posEl.TryGetInt32(out var pos))
                return ToolResult.Fail("\"position\" must be a whole number.", fallbackVis);
            position = pos;
        }

        if (!BoardStore.TryParseColumn(colRaw, out var column))
            return ToolResult.Fail("Invalid \"column\". Must be Backlog, Ready, InProgress, InReview, Blocked, or Done.", fallbackVis);

        var store = services.GetRequiredService<BoardStore>();
        var cardRes = await store.ResolveCardForTurnAsync(ctx, cardRef, boardRef, ct);
        if (!cardRes.Ok) return ToolResult.Fail(cardRes.Error!, fallbackVis);

        var session = services.GetRequiredService<IDocumentSession>();
        var board = (await session.LoadAsync<WorkBoard>(cardRes.Value!.BoardId, ct))!;
        var vis = BoardToolSupport.VisibilityFor(board);

        if (column is CardColumn.InReview or CardColumn.Done)
        {
            var activeSubagents = await new Meshstead.Rooms.ThreadActivityReader(session).CountActiveForCardAsync(cardRes.Value.Id, ct);
            if (activeSubagents > 0)
            {
                return ToolResult.Fail(
                    $"Cannot move card #{cardRes.Value.Number} to {column} while {activeSubagents} delegated subagent task(s) are still running for this card. Wait for their completion results to arrive in this thread first.",
                    vis);
            }
        }

        var actor = await BoardToolSupport.ActorAsync(ctx, services, ct);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var moved = await store.MoveCardAsync(cardRes.Value.Id, column, position, reason, actor, now, ct);

        if (!moved.Ok)
            return ToolResult.Fail(moved.Error!, vis);

        await BoardToolSupport.NotifyChangeAsync(services, ctx.Org.Value, board.Id, BoardChangeKinds.CardMoved, moved.Value!.Id, ct);
        await BoardToolSupport.PublishDispatchIfEligibleAsync(services, board, moved.Value!, ctx);
        return ToolResult.Ok(BoardToolSupport.FormatCardDetails(moved.Value!, board), vis);
    }
}

public sealed class CardAssignTool : ITool
{
    public const string Name = "card_assign";

    private const string Schema =
        """
        {
          "type": "object",
          "properties": {
            "card": { "type": "string", "description": "Card UUID or #number." },
            "board": { "type": "string", "maxLength": 100, "description": "Optional board name or UUID." },
            "assignee": { "type": "string", "maxLength": 100, "description": "Agent id, person id/name, or 'unassigned' to clear." },
            "assignee_kind": { "type": "string", "description": "Optional 'agent' or 'person'." }
          },
          "required": ["card"]
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Assign a Kanban card to an agent or person, or unassign it.",
        Schema,
        ToolEffect.Write,
        BoardToolSupport.Timeout,
        Group: ToolGroups.Boards);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var fallbackVis = Visibility.Of(Scope.Room(ctx.Room));
        if (!BoardToolSupport.TryParseObject(call.ArgumentsJson, out var root, out var err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "card", out var cardRef, out err) || cardRef is null)
            return ToolResult.Fail(err.Length > 0 ? err : "\"card\" is required.", fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "board", out var boardRef, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "assignee", out var assigneeRaw, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "assignee_kind", out var assigneeKind, out err))
            return ToolResult.Fail(err, fallbackVis);

        var store = services.GetRequiredService<BoardStore>();
        var cardRes = await store.ResolveCardForTurnAsync(ctx, cardRef, boardRef, ct);
        if (!cardRes.Ok) return ToolResult.Fail(cardRes.Error!, fallbackVis);

        var session = services.GetRequiredService<IDocumentSession>();
        var board = (await session.LoadAsync<WorkBoard>(cardRes.Value!.BoardId, ct))!;
        var vis = BoardToolSupport.VisibilityFor(board);

        var (assignee, assigneeErr) = await store.ResolveAssigneeAsync(ctx.Org.Value, assigneeRaw, assigneeKind, ct);
        if (assigneeErr is not null) return ToolResult.Fail(assigneeErr, vis);

        var previousAssignee = cardRes.Value.Assignee;
        var actor = await BoardToolSupport.ActorAsync(ctx, services, ct);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var updated = await store.AssignCardAsync(cardRes.Value.Id, assignee, actor, now, ct);

        if (!updated.Ok)
            return ToolResult.Fail(updated.Error!, vis);

        await BoardToolSupport.NotifyChangeAsync(services, ctx.Org.Value, board.Id, BoardChangeKinds.CardAssigned, updated.Value!.Id, ct);
        if (!BoardStore.IsSameAssignee(previousAssignee, assignee))
            await BoardToolSupport.PublishHumanAssignedDeliveryAsync(services, board, updated.Value!, actor, now);
        await BoardToolSupport.PublishDispatchIfEligibleAsync(services, board, updated.Value!, ctx);
        return ToolResult.Ok(BoardToolSupport.FormatCardDetails(updated.Value!, board), vis);
    }
}

public sealed class CardCommentTool : ITool
{
    public const string Name = "card_comment";

    private const string Schema =
        """
        {
          "type": "object",
          "properties": {
            "card": { "type": "string", "description": "Card UUID or #number." },
            "board": { "type": "string", "maxLength": 100, "description": "Optional board name or UUID." },
            "comment": { "type": "string", "minLength": 1, "maxLength": 8000 }
          },
          "required": ["card", "comment"]
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Add a progress, review, or QA comment to a Kanban card.",
        Schema,
        ToolEffect.Write,
        BoardToolSupport.Timeout,
        Group: ToolGroups.Boards);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var fallbackVis = Visibility.Of(Scope.Room(ctx.Room));
        if (!BoardToolSupport.TryParseObject(call.ArgumentsJson, out var root, out var err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "card", out var cardRef, out err) || cardRef is null)
            return ToolResult.Fail(err.Length > 0 ? err : "\"card\" is required.", fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "board", out var boardRef, out err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "comment", out var comment, out err) || comment is null)
            return ToolResult.Fail(err.Length > 0 ? err : "\"comment\" is required.", fallbackVis);

        var store = services.GetRequiredService<BoardStore>();
        var cardRes = await store.ResolveCardForTurnAsync(ctx, cardRef, boardRef, ct);
        if (!cardRes.Ok) return ToolResult.Fail(cardRes.Error!, fallbackVis);

        var session = services.GetRequiredService<IDocumentSession>();
        var board = (await session.LoadAsync<WorkBoard>(cardRes.Value!.BoardId, ct))!;
        var vis = BoardToolSupport.VisibilityFor(board);

        var actor = await BoardToolSupport.ActorAsync(ctx, services, ct);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var updated = await store.AddCommentAsync(cardRes.Value.Id, comment, actor, now, ct);

        if (!updated.Ok)
            return ToolResult.Fail(updated.Error!, vis);

        await BoardToolSupport.NotifyChangeAsync(services, ctx.Org.Value, board.Id, BoardChangeKinds.CardCommented, updated.Value!.Id, ct);
        if (updated.Value!.Comments.Count > 0)
            await BoardToolSupport.PublishHumanCommentDeliveriesAsync(services, session, board, updated.Value!, updated.Value!.Comments[^1], actor, ct);
        return ToolResult.Ok(BoardToolSupport.FormatCardDetails(updated.Value!, board), vis);
    }
}

public sealed class CardDispatchTool : ITool
{
    public const string Name = "card_dispatch";

    private const string Schema =
        """
        {
          "type": "object",
          "properties": {
            "card": { "type": "string", "description": "Card UUID or #number (e.g. '#1' or '1')." },
            "board": { "type": "string", "maxLength": 100, "description": "Optional board name or UUID to disambiguate #number." }
          },
          "required": ["card"]
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Dispatch an existing Kanban card to run immediately with its assigned agent (or the board's coordinator), even when auto-dispatch is disabled.",
        Schema,
        ToolEffect.Write,
        BoardToolSupport.Timeout,
        Group: ToolGroups.Boards);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var fallbackVis = Visibility.Of(Scope.Room(ctx.Room));
        if (!BoardToolSupport.TryParseObject(call.ArgumentsJson, out var root, out var err))
            return ToolResult.Fail(err, fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "card", out var cardRef, out err) || cardRef is null)
            return ToolResult.Fail(err.Length > 0 ? err : "\"card\" is required.", fallbackVis);
        if (!BoardToolSupport.TryReadOptionalString(root, "board", out var boardRef, out err))
            return ToolResult.Fail(err, fallbackVis);

        var store = services.GetRequiredService<BoardStore>();
        var cardRes = await store.ResolveCardForTurnAsync(ctx, cardRef, boardRef, ct);
        if (!cardRes.Ok) return ToolResult.Fail(cardRes.Error!, fallbackVis);

        var session = services.GetRequiredService<IDocumentSession>();
        var board = (await session.LoadAsync<WorkBoard>(cardRes.Value!.BoardId, ct))!;
        var vis = BoardToolSupport.VisibilityFor(board);

        var dispatchErr = await BoardToolSupport.TryDispatchCardAsync(services, board, cardRes.Value, ctx, ct);
        if (dispatchErr is not null)
            return ToolResult.Fail(dispatchErr, vis);

        return ToolResult.Ok(
            $"Dispatched card #{cardRes.Value.Number} ({cardRes.Value.LastDispatchSummary}).\n{BoardToolSupport.FormatCardDetails(cardRes.Value, board)}",
            vis);
    }
}
