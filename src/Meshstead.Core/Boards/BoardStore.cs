using System.Text.RegularExpressions;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Boards;

public sealed record BoardResult<T>(bool Ok, T? Value, string? Error)
{
    public static BoardResult<T> Success(T value) => new(true, value, null);
    public static BoardResult<T> Fail(string error) => new(false, default, error);
}

public sealed record CardUpdateSpec(
    string? Title = null,
    string? Description = null,
    CardPriority? Priority = null,
    IReadOnlyList<string>? Labels = null,
    IReadOnlyList<string>? AcceptanceCriteria = null,
    IReadOnlyList<string>? CheckCriteria = null,
    IReadOnlyList<string>? UncheckCriteria = null);

/// <summary>
/// Persistence and visibility rules for Kanban <see cref="WorkBoard"/> and <see cref="WorkCard"/> documents.
/// Shared by both the agent Kanban tools and the Wolverine HTTP endpoints.
/// </summary>
public sealed class BoardStore(IDocumentSession session, IOrgSnapshotSource snapshots)
{
    public const string UniqueBoardIndex = "idx_work_boards_org_scope_name";
    public const int WriteAttempts = 5;

    public static bool TryParseColumn(string? raw, out CardColumn column)
    {
        column = CardColumn.Backlog;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var normalized = raw.Trim().Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal);
        return Enum.TryParse(normalized, ignoreCase: true, out column) && Enum.IsDefined(column);
    }

    public static bool TryParsePriority(string? raw, out CardPriority priority)
    {
        priority = CardPriority.Medium;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return Enum.TryParse(raw.Trim(), ignoreCase: true, out priority) && Enum.IsDefined(priority);
    }

    public static (List<string> Labels, string? Error) NormalizeLabels(IEnumerable<string>? raw)
    {
        if (raw is null) return ([], null);
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in raw)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            var trimmed = item.Trim();
            if (trimmed.Length > WorkCard.MaxLabelChars)
                return ([], $"Each label can be at most {WorkCard.MaxLabelChars} characters.");
            if (seen.Add(trimmed)) list.Add(trimmed);
        }
        if (list.Count > WorkCard.MaxLabels)
            return ([], $"A card can have at most {WorkCard.MaxLabels} labels.");
        return (list, null);
    }

    public static (List<AcceptanceCriterion> Criteria, string? Error) BuildCriteria(IEnumerable<string>? raw)
    {
        if (raw is null) return ([], null);
        var list = new List<AcceptanceCriterion>();
        foreach (var item in raw)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            var trimmed = item.Trim();
            if (trimmed.Length > WorkCard.MaxCriterionChars)
                return ([], $"Each acceptance criterion can be at most {WorkCard.MaxCriterionChars} characters.");
            list.Add(new AcceptanceCriterion { Id = Guid.NewGuid(), Text = trimmed, Checked = false });
        }
        if (list.Count > WorkCard.MaxCriteria)
            return ([], $"A card can have at most {WorkCard.MaxCriteria} acceptance criteria.");
        return (list, null);
    }

    public static Scope ScopeOf(WorkBoard board) =>
        Scope.TryParse(board.Scope, out var s) ? s : throw new InvalidOperationException($"Board {board.Id} has an unreadable scope.");

    public static bool CanSee(WorkBoard board, PersonId viewer, OrgSnapshot org) =>
        Scope.TryParse(board.Scope, out var s) && VisibilityPolicy.CanSee(viewer, Visibility.Of(s), org);

    public static bool UsableFor(WorkBoard board, TurnContext ctx, OrgSnapshot org) =>
        Scope.TryParse(board.Scope, out var s) && VisibilityPolicy.UsableFor(ctx.Audience, Visibility.Of(s), org);

    public async Task<IReadOnlyList<WorkBoard>> VisibleBoardsForTurnAsync(TurnContext ctx, CancellationToken ct)
    {
        var org = await snapshots.GetAsync(ctx.Org, ct);
        var all = await session.Query<WorkBoard>()
            .Where(b => b.OrgId == ctx.Org.Value && !b.Archived)
            .ToListAsync(ct);
        return [.. all.Where(b => UsableFor(b, ctx, org)).OrderBy(b => b.NameKey, StringComparer.Ordinal).ThenBy(b => b.CreatedAt)];
    }

    public Task<IReadOnlyList<WorkBoard>> VisibleBoardsForPersonAsync(Guid orgId, PersonId viewer, bool includeArchived, CancellationToken ct) =>
        VisibleBoardsForPersonAsync(session, snapshots, orgId, viewer, includeArchived, ct);

    public static async Task<IReadOnlyList<WorkBoard>> VisibleBoardsForPersonAsync(
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        Guid orgId,
        PersonId viewer,
        bool includeArchived,
        CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(orgId), ct);
        var all = await session.Query<WorkBoard>()
            .Where(b => b.OrgId == orgId && (includeArchived || !b.Archived))
            .ToListAsync(ct);
        return [.. all.Where(b => CanSee(b, viewer, org)).OrderBy(b => b.NameKey, StringComparer.Ordinal).ThenBy(b => b.CreatedAt)];
    }

    public async Task<BoardResult<WorkBoard>> ResolveBoardForTurnAsync(
        TurnContext ctx,
        string? boardRef,
        bool autoCreateDefault,
        CardActor actor,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var visible = await VisibleBoardsForTurnAsync(ctx, ct);
        if (!string.IsNullOrWhiteSpace(boardRef))
        {
            var trimmed = boardRef.Trim();
            if (Guid.TryParse(trimmed, out var id))
            {
                var byId = visible.FirstOrDefault(b => b.Id == id);
                return byId is not null
                    ? BoardResult<WorkBoard>.Success(byId)
                    : BoardResult<WorkBoard>.Fail($"No visible board found with id {id}.");
            }
            var key = WorkBoard.KeyFor(trimmed);
            var matches = visible.Where(b => b.NameKey == key).ToList();
            if (matches.Count == 1) return BoardResult<WorkBoard>.Success(matches[0]);
            if (matches.Count > 1)
            {
                var roomScope = Scope.Room(ctx.Room).ToString();
                if (matches.FirstOrDefault(b => b.Scope == roomScope) is { } roomBoard)
                    return BoardResult<WorkBoard>.Success(roomBoard);
                return BoardResult<WorkBoard>.Fail($"Multiple visible boards are named “{trimmed}”; specify the board id.");
            }
            return BoardResult<WorkBoard>.Fail($"No visible board named “{trimmed}”.");
        }

        if (visible.Count == 1) return BoardResult<WorkBoard>.Success(visible[0]);
        if (visible.Count > 1)
        {
            var names = string.Join(", ", visible.Select(b => $"“{b.Name}” ({b.Id})"));
            return BoardResult<WorkBoard>.Fail($"Multiple boards exist ({names}). Specify \"board\" by name or id.");
        }

        if (!autoCreateDefault)
            return BoardResult<WorkBoard>.Fail("No boards exist yet.");

        var room = await session.LoadAsync<Room>(ctx.Room.Value, ct);
        var scope = room?.Kind == RoomKind.Shared ? Scope.Room(ctx.Room) : Scope.Org(ctx.Org);
        Guid? roomId = room?.Kind == RoomKind.Shared ? ctx.Room.Value : null;
        return await CreateBoardAsync(ctx.Org.Value, "Main Board", "Team Kanban work board", scope, roomId, actor, now, ct);
    }

    public async Task<BoardResult<WorkBoard>> CreateBoardAsync(
        Guid orgId,
        string name,
        string? description,
        Scope scope,
        Guid? roomId,
        CardActor actor,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var trimmedName = name.Trim();
        if (trimmedName.Length is 0 or > WorkBoard.MaxNameChars)
            return BoardResult<WorkBoard>.Fail($"Board name must be 1 to {WorkBoard.MaxNameChars} characters.");
        var trimmedDesc = description?.Trim() ?? "";
        if (trimmedDesc.Length > WorkBoard.MaxDescriptionChars)
            return BoardResult<WorkBoard>.Fail($"Board description can be at most {WorkBoard.MaxDescriptionChars} characters.");

        var key = WorkBoard.KeyFor(trimmedName);
        var scopeText = scope.ToString();

        for (var attempt = 1; ; attempt++)
        {
            session.EjectAllPendingChanges();
            var existing = await session.Query<WorkBoard>()
                .FirstOrDefaultAsync(b => b.OrgId == orgId && b.Scope == scopeText && b.LiveNameKey == key && !b.Archived, ct);
            if (existing is not null)
                return BoardResult<WorkBoard>.Success(existing);

            var board = new WorkBoard
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                Name = trimmedName,
                NameKey = key,
                LiveNameKey = key,
                Description = trimmedDesc,
                Scope = scopeText,
                RoomId = roomId,
                NextCardNumber = 1,
                CreatedByKind = actor.Kind,
                CreatedById = actor.Id,
                CreatedByName = actor.DisplayName,
                CreatedAt = now,
                UpdatedAt = now,
            };
            session.Insert(board);
            try
            {
                await session.SaveChangesAsync(ct);
                return BoardResult<WorkBoard>.Success(board);
            }
            catch (Exception e) when (StoreRaces.IsLostRace(e))
            {
                if (attempt == WriteAttempts)
                    return BoardResult<WorkBoard>.Fail("Could not create board due to concurrent updates; try again.");
            }
        }
    }

    public async Task<BoardResult<WorkCard>> ResolveCardForTurnAsync(
        TurnContext ctx,
        string cardRef,
        string? boardRef,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cardRef))
            return BoardResult<WorkCard>.Fail("\"card\" is required.");

        var visibleBoards = await VisibleBoardsForTurnAsync(ctx, ct);
        if (visibleBoards.Count == 0)
            return BoardResult<WorkCard>.Fail("No visible boards found.");

        var trimmed = cardRef.Trim();
        if (Guid.TryParse(trimmed, out var cardId))
        {
            var card = await session.LoadAsync<WorkCard>(cardId, ct);
            if (card is null || card.OrgId != ctx.Org.Value || visibleBoards.All(b => b.Id != card.BoardId))
                return BoardResult<WorkCard>.Fail($"No visible card found with id {cardId}.");
            return BoardResult<WorkCard>.Success(card);
        }

        var numText = trimmed.StartsWith('#') ? trimmed[1..] : trimmed;
        if (!int.TryParse(numText, out var number) || number < 1)
            return BoardResult<WorkCard>.Fail($"Card reference “{trimmed}” must be a card UUID or #number.");

        IReadOnlyList<WorkBoard> targetBoards = visibleBoards;
        if (!string.IsNullOrWhiteSpace(boardRef))
        {
            var resolved = await ResolveBoardForTurnAsync(ctx, boardRef, autoCreateDefault: false, CardActor.Agent(ctx.Agent.Value, ctx.Agent.Value), DateTimeOffset.UtcNow, ct);
            if (!resolved.Ok) return BoardResult<WorkCard>.Fail(resolved.Error!);
            targetBoards = [resolved.Value!];
        }

        var boardIds = targetBoards.Select(b => b.Id).ToArray();
        var matches = await session.Query<WorkCard>()
            .Where(c => c.OrgId == ctx.Org.Value && boardIds.Contains(c.BoardId) && c.Number == number)
            .ToListAsync(ct);

        if (matches.Count == 1) return BoardResult<WorkCard>.Success(matches[0]);
        if (matches.Count == 0) return BoardResult<WorkCard>.Fail($"No card #{number} found.");
        return BoardResult<WorkCard>.Fail($"Multiple boards have a card #{number}; specify \"board\" or use the card UUID.");
    }

    public async Task<(CardAssignee? Assignee, string? Error)> ResolveAssigneeAsync(
        Guid orgId,
        string? assigneeId,
        string? assigneeKind,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(assigneeId))
            return (null, null);

        var trimmed = assigneeId.Trim();
        if (string.Equals(trimmed, "unassigned", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
            return (null, null);

        AssigneeKind? parsedKind = null;
        if (!string.IsNullOrWhiteSpace(assigneeKind))
        {
            if (!Enum.TryParse<AssigneeKind>(assigneeKind.Trim(), ignoreCase: true, out var k) || !Enum.IsDefined(k))
                return (null, "\"assignee_kind\" must be \"agent\" or \"person\".");
            parsedKind = k;
        }

        if (parsedKind is null or AssigneeKind.Agent)
        {
            var agents = await session.Query<AgentDefinition>().Where(a => a.OrgId == orgId).ToListAsync(ct);
            var byId = agents.FirstOrDefault(a => string.Equals(a.Id, trimmed, StringComparison.OrdinalIgnoreCase));
            if (byId is not null)
                return (new CardAssignee(AssigneeKind.Agent, byId.Id, byId.DisplayName), null);

            var byName = agents.Where(a => string.Equals(a.DisplayName.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byName.Count == 1)
                return (new CardAssignee(AssigneeKind.Agent, byName[0].Id, byName[0].DisplayName), null);

            if (parsedKind == AssigneeKind.Agent)
                return (null, $"No agent named “{trimmed}” exists in this organization.");
        }

        if (parsedKind is null or AssigneeKind.Person)
        {
            var people = await session.Query<Person>().Where(p => p.OrgId == orgId).ToListAsync(ct);
            if (Guid.TryParse(trimmed, out var personId))
            {
                var person = people.FirstOrDefault(p => p.Id == personId);
                return person is not null
                    ? (new CardAssignee(AssigneeKind.Person, person.Id.ToString(), person.DisplayName), null)
                    : (null, $"No person with id {personId} exists in this organization.");
            }
            var byName = people.Where(p => string.Equals(p.DisplayName.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byName.Count == 1)
                return (new CardAssignee(AssigneeKind.Person, byName[0].Id.ToString(), byName[0].DisplayName), null);
            if (byName.Count > 1)
                return (null, $"Multiple people are named “{trimmed}”; specify their person id.");
            if (parsedKind == AssigneeKind.Person)
                return (null, $"No person named “{trimmed}” exists in this organization.");
        }

        return (null, $"Could not find an agent or person matching “{trimmed}” in this organization.");
    }

    /// <summary>
    /// Pure shared card-creation transition: increments <see cref="WorkBoard.NextCardNumber"/>, updates
    /// <see cref="WorkBoard.UpdatedAt"/>, builds the <see cref="WorkCard"/>, and appends its audit entries.
    /// </summary>
    public static WorkCard AllocateNewCard(
        WorkBoard board,
        string title,
        string description,
        CardColumn column,
        int? topPosition,
        CardPriority priority,
        List<string> labels,
        List<AcceptanceCriterion> criteria,
        CardAssignee? assignee,
        Guid? linkedThreadId,
        CardActor actor,
        DateTimeOffset now)
    {
        var number = board.NextCardNumber < 1 ? 1 : board.NextCardNumber;
        board.NextCardNumber = number + 1;
        board.UpdatedAt = now;

        var card = new WorkCard
        {
            Id = Guid.NewGuid(),
            OrgId = board.OrgId,
            BoardId = board.Id,
            Number = number,
            Title = title,
            Description = description,
            Column = column,
            Position = (topPosition ?? -1) + 1,
            Priority = priority,
            Labels = labels,
            AcceptanceCriteria = criteria,
            Assignee = assignee,
            LinkedThreadId = linkedThreadId,
            CreatedByKind = actor.Kind,
            CreatedById = actor.Id,
            CreatedByName = actor.DisplayName,
            CreatedAt = now,
            UpdatedAt = now,
        };
        card.RecordAudit("created", actor, $"Created #{number} in {column}", now);
        if (assignee is not null)
            card.RecordAudit("assigned", actor, $"Assigned to {assignee.DisplayName} ({assignee.Kind.ToString().ToLowerInvariant()})", now);

        return card;
    }

    public async Task<BoardResult<WorkCard>> CreateCardAsync(
        Guid boardId,
        string title,
        string? description,
        CardColumn column,
        CardPriority priority,
        IReadOnlyList<string>? labels,
        IReadOnlyList<string>? acceptanceCriteria,
        CardAssignee? assignee,
        CardActor actor,
        DateTimeOffset now,
        Guid? linkedThreadId,
        CancellationToken ct)
    {
        var trimmedTitle = title.Trim();
        if (trimmedTitle.Length is 0 or > WorkCard.MaxTitleChars)
            return BoardResult<WorkCard>.Fail($"Card title must be 1 to {WorkCard.MaxTitleChars} characters.");
        var trimmedDesc = description?.Trim() ?? "";
        if (trimmedDesc.Length > WorkCard.MaxDescriptionChars)
            return BoardResult<WorkCard>.Fail($"Card description can be at most {WorkCard.MaxDescriptionChars} characters.");
        var (normalizedLabels, labelErr) = NormalizeLabels(labels);
        if (labelErr is not null) return BoardResult<WorkCard>.Fail(labelErr);
        var (criteria, critErr) = BuildCriteria(acceptanceCriteria);
        if (critErr is not null) return BoardResult<WorkCard>.Fail(critErr);

        for (var attempt = 1; ; attempt++)
        {
            session.EjectAllPendingChanges();
            var board = await session.LoadAsync<WorkBoard>(boardId, ct);
            if (board is null || board.Archived)
                return BoardResult<WorkCard>.Fail("Board not found or is archived.");

            var topCard = await session.Query<WorkCard>()
                .Where(c => c.BoardId == boardId && c.Column == column)
                .OrderByDescending(c => c.Position)
                .FirstOrDefaultAsync(ct);

            var card = AllocateNewCard(
                board,
                trimmedTitle,
                trimmedDesc,
                column,
                topCard?.Position,
                priority,
                normalizedLabels,
                criteria,
                assignee,
                linkedThreadId,
                actor,
                now);

            session.Update(board);
            session.Insert(card);
            try
            {
                await session.SaveChangesAsync(ct);
                return BoardResult<WorkCard>.Success(card);
            }
            catch (Exception e) when (StoreRaces.IsLostRace(e))
            {
                if (attempt == WriteAttempts)
                    return BoardResult<WorkCard>.Fail("Board was busy with concurrent updates; try again.");
            }
        }
    }

    public Task<BoardResult<WorkCard>> UpdateCardAsync(Guid cardId, CardUpdateSpec spec, CardActor actor, DateTimeOffset now, CancellationToken ct) =>
        MutateCardAsync(cardId, card => ApplyUpdate(card, spec, actor, now), ct);

    public async Task<BoardResult<WorkCard>> MoveCardAsync(Guid cardId, CardColumn column, int? position, string? reason, CardActor actor, DateTimeOffset now, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            session.EjectAllPendingChanges();
            var card = await session.LoadAsync<WorkCard>(cardId, ct);
            if (card is null) return BoardResult<WorkCard>.Fail("Card not found.");

            var err = ApplyMove(card, column, position, reason, actor, now);
            if (err is not null) return BoardResult<WorkCard>.Fail(err);

            var siblings = await session.Query<WorkCard>()
                .Where(c => c.BoardId == card.BoardId && c.Column == column && c.Id != card.Id)
                .ToListAsync(ct);

            var changed = ReorderColumnCards(card, siblings, position);
            foreach (var updated in changed)
                session.Update(updated);

            try
            {
                await session.SaveChangesAsync(ct);
                return BoardResult<WorkCard>.Success(card);
            }
            catch (Exception e) when (StoreRaces.IsLostRace(e))
            {
                if (attempt == WriteAttempts)
                    return BoardResult<WorkCard>.Fail("Card was busy with concurrent updates; try again.");
            }
        }
    }

    public Task<BoardResult<WorkCard>> AssignCardAsync(Guid cardId, CardAssignee? assignee, CardActor actor, DateTimeOffset now, CancellationToken ct) =>
        MutateCardAsync(cardId, card =>
        {
            ApplyAssign(card, assignee, actor, now);
            return null;
        }, ct);

    public async Task<BoardResult<(WorkCard Card, WorkCardCommentRecord Comment)>> AddCommentAsync(
        Guid cardId,
        string body,
        CardActor actor,
        DateTimeOffset now,
        CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            session.EjectAllPendingChanges();
            var card = await session.LoadAsync<WorkCard>(cardId, ct);
            if (card is null) return BoardResult<(WorkCard, WorkCardCommentRecord)>.Fail("Card not found.");

            var (comment, err) = CreateComment(card, body, actor, now);
            if (err is not null) return BoardResult<(WorkCard, WorkCardCommentRecord)>.Fail(err);

            session.Insert(comment!);
            session.Update(card);
            try
            {
                await session.SaveChangesAsync(ct);
                return BoardResult<(WorkCard, WorkCardCommentRecord)>.Success((card, comment!));
            }
            catch (Exception e) when (StoreRaces.IsLostRace(e))
            {
                if (attempt == WriteAttempts)
                    return BoardResult<(WorkCard, WorkCardCommentRecord)>.Fail("Card was busy with concurrent updates; try again.");
            }
        }
    }

    public static async Task<IReadOnlyList<WorkCardCommentRecord>> LoadCommentsForCardAsync(
        IQuerySession session,
        Guid cardId,
        CancellationToken ct)
    {
        var comments = await session.Query<WorkCardCommentRecord>()
            .Where(c => c.CardId == cardId)
            .OrderBy(c => c.CreatedAt)
            .ThenBy(c => c.Id)
            .ToListAsync(ct);
        return comments;
    }

    public static async Task<Dictionary<Guid, List<WorkCardCommentRecord>>> LoadCommentsForBoardAsync(
        IQuerySession session,
        Guid orgId,
        Guid boardId,
        CancellationToken ct)
    {
        var rows = await session.Query<WorkCardCommentRecord>()
            .Where(c => c.OrgId == orgId && c.BoardId == boardId)
            .OrderBy(c => c.CreatedAt)
            .ThenBy(c => c.Id)
            .ToListAsync(ct);

        var map = new Dictionary<Guid, List<WorkCardCommentRecord>>();
        foreach (var row in rows)
        {
            if (!map.TryGetValue(row.CardId, out var list))
            {
                list = [];
                map[row.CardId] = list;
            }
            list.Add(row);
        }
        return map;
    }

    public static async Task<IReadOnlyList<WorkCardCommentRecord>> LoadRecentCommentsForCardAsync(
        IQuerySession session,
        Guid cardId,
        int count,
        CancellationToken ct)
    {
        if (count <= 0)
            return [];

        var newestFirst = await session.Query<WorkCardCommentRecord>()
            .Where(c => c.CardId == cardId)
            .OrderByDescending(c => c.CreatedAt)
            .ThenByDescending(c => c.Id)
            .Take(count)
            .ToListAsync(ct);

        if (newestFirst.Count <= 1)
            return newestFirst;

        var list = newestFirst.ToList();
        list.Reverse();
        return list;
    }

    public static string? ApplyUpdate(WorkCard card, CardUpdateSpec spec, CardActor actor, DateTimeOffset now)
    {
        var changes = new List<string>();
        if (spec.Title is not null)
        {
            var trimmed = spec.Title.Trim();
            if (trimmed.Length is 0 or > WorkCard.MaxTitleChars)
                return $"Card title must be 1 to {WorkCard.MaxTitleChars} characters.";
            if (!string.Equals(card.Title, trimmed, StringComparison.Ordinal))
            {
                card.Title = trimmed;
                changes.Add("title");
            }
        }
        if (spec.Description is not null)
        {
            var trimmed = spec.Description.Trim();
            if (trimmed.Length > WorkCard.MaxDescriptionChars)
                return $"Card description can be at most {WorkCard.MaxDescriptionChars} characters.";
            if (!string.Equals(card.Description, trimmed, StringComparison.Ordinal))
            {
                card.Description = trimmed;
                changes.Add("description");
            }
        }
        if (spec.Priority is { } p && card.Priority != p)
        {
            card.Priority = p;
            changes.Add($"priority={p}");
        }
        if (spec.Labels is not null)
        {
            var (labels, err) = NormalizeLabels(spec.Labels);
            if (err is not null) return err;
            card.Labels = labels;
            changes.Add("labels");
        }
        if (spec.AcceptanceCriteria is not null)
        {
            var (criteria, err) = BuildCriteria(spec.AcceptanceCriteria);
            if (err is not null) return err;
            card.AcceptanceCriteria = criteria;
            changes.Add("acceptance_criteria");
        }
        if (spec.CheckCriteria is { Count: > 0 })
        {
            ToggleCriteria(card.AcceptanceCriteria, spec.CheckCriteria, check: true);
            changes.Add("checked_criteria");
        }
        if (spec.UncheckCriteria is { Count: > 0 })
        {
            ToggleCriteria(card.AcceptanceCriteria, spec.UncheckCriteria, check: false);
            changes.Add("unchecked_criteria");
        }
        if (changes.Count > 0)
        {
            card.UpdatedAt = now;
            card.RecordAudit("updated", actor, $"Updated {string.Join(", ", changes)}", now);
        }
        return null;
    }

    public static string? ApplyMove(WorkCard card, CardColumn column, int? position, string? reason, CardActor actor, DateTimeOffset now)
    {
        var cleanReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (cleanReason is { Length: > WorkCard.MaxBlockedReasonChars })
            return $"Blocked reason can be at most {WorkCard.MaxBlockedReasonChars} characters.";

        var previous = card.Column;
        card.Column = column;
        if (position is { } pos) card.Position = Math.Max(0, pos);
        card.BlockedReason = column == CardColumn.Blocked ? cleanReason ?? card.BlockedReason : null;
        card.UpdatedAt = now;

        var summary = previous == column
            ? $"Updated position in {column}"
            : $"Moved from {previous} to {column}";
        if (column == CardColumn.Blocked && !string.IsNullOrWhiteSpace(card.BlockedReason))
            summary += $" ({card.BlockedReason})";
        else if (cleanReason is not null && column != CardColumn.Blocked)
            summary += $" ({cleanReason})";

        card.RecordAudit("moved", actor, summary, now);
        return null;
    }

    /// <summary>
    /// Inserts <paramref name="movedCard"/> at clamped <paramref name="position"/> (or end of column when null) among
    /// <paramref name="targetColumnCards"/> and renumbers positions <c>0..N-1</c>. Returns all cards whose position
    /// changed (always including <paramref name="movedCard"/>).
    /// </summary>
    public static List<WorkCard> ReorderColumnCards(WorkCard movedCard, IEnumerable<WorkCard> targetColumnCards, int? position)
    {
        var ordered = targetColumnCards
            .Where(c => c.Id != movedCard.Id)
            .OrderBy(c => c.Position)
            .ThenBy(c => c.Number)
            .ThenBy(c => c.Id)
            .ToList();

        var insertAt = position is { } pos
            ? Math.Clamp(pos, 0, ordered.Count)
            : ordered.Count;
        ordered.Insert(insertAt, movedCard);

        var changed = new List<WorkCard>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var item = ordered[i];
            if (item.Id == movedCard.Id)
            {
                item.Position = i;
                changed.Add(item);
            }
            else if (item.Position != i)
            {
                item.Position = i;
                changed.Add(item);
            }
        }

        return changed;
    }

    public static bool TryParsePersonAssignee(CardAssignee? assignee, out Guid personId)
    {
        personId = Guid.Empty;
        return assignee is { Kind: AssigneeKind.Person } && Guid.TryParse(assignee.Id, out personId) && personId != Guid.Empty;
    }

    public static bool IsSameAssignee(CardAssignee? a, CardAssignee? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        return a.Kind == b.Kind && string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Finds active organization people explicitly <c>@mentioned</c> in <paramref name="text"/>
    /// (by full display name or unambiguous first word), ignoring fenced and inline code spans.
    /// </summary>
    public static IReadOnlyList<Guid> FindMentionedPeople(string text, IReadOnlyList<Person> orgPeople, Guid? excludePersonId = null)
    {
        if (string.IsNullOrWhiteSpace(text) || orgPeople.Count == 0)
            return [];

        var stripped = Regex.Replace(text, @"```[\s\S]*?```|~~~[\s\S]*?~~~", " ");
        stripped = Regex.Replace(stripped, @"`[^`]*`", " ");

        var active = orgPeople
            .Where(p => p.IsActive && !string.IsNullOrWhiteSpace(p.DisplayName))
            .ToList();
        if (active.Count == 0)
            return [];

        static string FirstWord(string name) =>
            name.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";

        var firstWordCounts = active
            .GroupBy(p => FirstWord(p.DisplayName), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var mentioned = new List<Guid>();
        var seen = new HashSet<Guid>();
        foreach (var person in active)
        {
            if (excludePersonId is { } ex && person.Id == ex)
                continue;

            var name = person.DisplayName.Trim();
            var matched = HasAtMention(stripped, name);
            if (!matched)
            {
                var first = FirstWord(name);
                if (first.Length > 0
                    && first.Length < name.Length
                    && firstWordCounts.TryGetValue(first, out var count)
                    && count == 1)
                {
                    matched = HasAtMention(stripped, first);
                }
            }

            if (matched && seen.Add(person.Id))
                mentioned.Add(person.Id);
        }

        return mentioned;
    }

    private static bool HasAtMention(string text, string token) =>
        Regex.IsMatch(text, $@"(?<![\w@./-])@{Regex.Escape(token)}(?![\w-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static void ApplyAssign(WorkCard card, CardAssignee? assignee, CardActor actor, DateTimeOffset now)
    {
        card.Assignee = assignee;
        card.UpdatedAt = now;
        if (assignee is null)
            card.RecordAudit("unassigned", actor, "Unassigned card", now);
        else
            card.RecordAudit("assigned", actor, $"Assigned to {assignee.DisplayName} ({assignee.Kind.ToString().ToLowerInvariant()})", now);
    }

    public static string? ApplySettings(
        WorkBoard board,
        bool autoDispatch,
        string? reviewerAgentId,
        string? coordinatorAgentId,
        int maxConcurrentDispatches,
        int maxHandoffsPerCard,
        bool denyAndCarryOn,
        DateTimeOffset now,
        Guid? workflowRoomId = null,
        bool allowCodeShip = false)
    {
        if (maxConcurrentDispatches is < 1 or > 10)
            return "Max concurrent dispatches must be between 1 and 10.";
        if (maxHandoffsPerCard is < 1 or > 20)
            return "Max handoffs per card must be between 1 and 20.";

        board.AutoDispatch = autoDispatch;
        board.ReviewerAgentId = string.IsNullOrWhiteSpace(reviewerAgentId) ? null : reviewerAgentId.Trim();
        board.CoordinatorAgentId = string.IsNullOrWhiteSpace(coordinatorAgentId) ? null : coordinatorAgentId.Trim();
        board.WorkflowRoomId = workflowRoomId;
        board.MaxConcurrentDispatches = maxConcurrentDispatches;
        board.MaxHandoffsPerCard = maxHandoffsPerCard;
        board.DenyAndCarryOn = denyAndCarryOn;
        board.AllowCodeShip = allowCodeShip;
        board.UpdatedAt = now;
        return null;
    }

    public static string? ValidateComment(WorkCard card, string? body)
    {
        var trimmed = body?.Trim() ?? "";
        if (trimmed.Length is 0 or > WorkCard.MaxCommentChars)
            return $"Comment must be 1 to {WorkCard.MaxCommentChars} characters.";
        if (card.CommentCount >= WorkCard.MaxComments)
            return $"A card can have at most {WorkCard.MaxComments} comments.";
        return null;
    }

    public static (WorkCardCommentRecord? Comment, string? Error) CreateComment(
        WorkCard card,
        string body,
        CardActor actor,
        DateTimeOffset now)
    {
        var err = ValidateComment(card, body);
        if (err is not null)
            return (null, err);

        var trimmed = body.Trim();
        var comment = new WorkCardCommentRecord
        {
            Id = Guid.NewGuid(),
            OrgId = card.OrgId,
            BoardId = card.BoardId,
            CardId = card.Id,
            AuthorKind = actor.Kind,
            AuthorId = actor.Id,
            AuthorName = actor.DisplayName,
            Body = trimmed,
            CreatedAt = now,
        };
        card.CommentCount++;
        card.UpdatedAt = now;
        card.RecordAudit("commented", actor, $"Commented: {(trimmed.Length <= 80 ? trimmed : trimmed[..80] + "...")}", now);
        return (comment, null);
    }

    private static void ToggleCriteria(List<AcceptanceCriterion> criteria, IReadOnlyList<string> selectors, bool check)
    {
        foreach (var raw in selectors)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var sel = raw.Trim();
            if (Guid.TryParse(sel, out var cid) && criteria.FirstOrDefault(c => c.Id == cid) is { } byId)
            {
                byId.Checked = check;
                continue;
            }
            if (int.TryParse(sel, out var oneBased) && oneBased >= 1 && oneBased <= criteria.Count)
            {
                criteria[oneBased - 1].Checked = check;
                continue;
            }
            foreach (var c in criteria.Where(c => c.Text.Contains(sel, StringComparison.OrdinalIgnoreCase)))
                c.Checked = check;
        }
    }

    private async Task<BoardResult<WorkCard>> MutateCardAsync(Guid cardId, Func<WorkCard, string?> mutate, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            session.EjectAllPendingChanges();
            var card = await session.LoadAsync<WorkCard>(cardId, ct);
            if (card is null) return BoardResult<WorkCard>.Fail("Card not found.");

            var err = mutate(card);
            if (err is not null) return BoardResult<WorkCard>.Fail(err);

            session.Update(card);
            try
            {
                await session.SaveChangesAsync(ct);
                return BoardResult<WorkCard>.Success(card);
            }
            catch (Exception e) when (StoreRaces.IsLostRace(e))
            {
                if (attempt == WriteAttempts)
                    return BoardResult<WorkCard>.Fail("Card was busy with concurrent updates; try again.");
            }
        }
    }

    public static Task<long> CountPersonal(Marten.Services.BatchQuerying.IBatchedQuery batch, Guid orgId, Guid personId)
    {
        var scope = Scope.Person(new PersonId(personId)).ToString();
        return batch.Query<WorkBoard>()
            .Where(b => b.OrgId == orgId && b.Scope == scope)
            .Count();
    }

    public static Task<IReadOnlyList<WorkBoard>> ListPersonalForEraseAsync(
        IQuerySession session,
        Guid orgId,
        Guid personId,
        CancellationToken ct)
    {
        var scope = Scope.Person(new PersonId(personId)).ToString();
        return session.Query<WorkBoard>()
            .Where(b => b.OrgId == orgId && b.Scope == scope)
            .ToListAsync(ct);
    }

    public static async Task<IReadOnlyList<WorkCard>> ListCardsForBoardsAsync(
        IQuerySession session,
        Guid orgId,
        IReadOnlyCollection<Guid> boardIds,
        CancellationToken ct)
    {
        if (boardIds.Count == 0) return [];
        var ids = boardIds.ToArray();
        return await session.Query<WorkCard>()
            .Where(c => c.OrgId == orgId && ids.Contains(c.BoardId))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Anonymizes cached display names for an erased person on surviving shared <see cref="WorkBoard"/> and <see cref="WorkCard"/>
    /// documents, clearing person assignment on non-terminal cards and replacing cached names with <see cref="Person.ErasedDisplayName"/>.
    /// </summary>
    public static async Task ScrubErasedPersonAsync(
        IDocumentSession session,
        Guid orgId,
        Guid personId,
        IReadOnlySet<Guid> erasedBoardIds,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var personScope = Scope.Person(new PersonId(personId)).ToString();
        var personIdStr = personId.ToString();

        var sharedBoards = await session.Query<WorkBoard>()
            .Where(b => b.OrgId == orgId && b.Scope != personScope)
            .ToListAsync(ct);

        foreach (var board in sharedBoards)
        {
            if (erasedBoardIds.Contains(board.Id)) continue;
            if (IsPersonMatch(board.CreatedByKind, board.CreatedById, personIdStr)
                && !string.Equals(board.CreatedByName, Person.ErasedDisplayName, StringComparison.Ordinal))
            {
                board.CreatedByName = Person.ErasedDisplayName;
                board.UpdatedAt = now;
                session.Update(board);
            }
        }

        var cards = await session.Query<WorkCard>()
            .Where(c => c.OrgId == orgId)
            .ToListAsync(ct);

        foreach (var card in cards)
        {
            if (erasedBoardIds.Contains(card.BoardId)) continue;
            var changed = false;

            if (IsPersonMatch(card.CreatedByKind, card.CreatedById, personIdStr)
                && !string.Equals(card.CreatedByName, Person.ErasedDisplayName, StringComparison.Ordinal))
            {
                card.CreatedByName = Person.ErasedDisplayName;
                changed = true;
            }

            if (TryParsePersonAssignee(card.Assignee, out var assigneePid) && assigneePid == personId)
            {
                if (card.Column != CardColumn.Done)
                {
                    card.Assignee = null;
                    changed = true;
                }
                else if (!string.Equals(card.Assignee!.DisplayName, Person.ErasedDisplayName, StringComparison.Ordinal))
                {
                    card.Assignee = card.Assignee with { DisplayName = Person.ErasedDisplayName };
                    changed = true;
                }
            }

            foreach (var comment in card.Comments)
            {
                if (IsPersonMatch(comment.AuthorKind, comment.AuthorId, personIdStr)
                    && !string.Equals(comment.AuthorName, Person.ErasedDisplayName, StringComparison.Ordinal))
                {
                    comment.AuthorName = Person.ErasedDisplayName;
                    changed = true;
                }
            }

            foreach (var entry in card.AuditTrail)
            {
                if (IsPersonMatch(entry.ActorKind, entry.ActorId, personIdStr)
                    && !string.Equals(entry.ActorName, Person.ErasedDisplayName, StringComparison.Ordinal))
                {
                    entry.ActorName = Person.ErasedDisplayName;
                    changed = true;
                }
            }

            if (changed)
            {
                card.UpdatedAt = now;
                session.Update(card);
            }
        }

        var commentRecords = await session.Query<WorkCardCommentRecord>()
            .Where(c => c.OrgId == orgId)
            .ToListAsync(ct);

        foreach (var comment in commentRecords)
        {
            if (erasedBoardIds.Contains(comment.BoardId)) continue;
            if (IsPersonMatch(comment.AuthorKind, comment.AuthorId, personIdStr)
                && !string.Equals(comment.AuthorName, Person.ErasedDisplayName, StringComparison.Ordinal))
            {
                comment.AuthorName = Person.ErasedDisplayName;
                session.Update(comment);
            }
        }
    }

    private static bool IsPersonMatch(string? kind, string? id, string personIdStr) =>
        string.Equals(kind, "Person", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(id)
        && (string.Equals(id, personIdStr, StringComparison.OrdinalIgnoreCase)
            || (Guid.TryParse(id, out var parsed) && string.Equals(parsed.ToString(), personIdStr, StringComparison.OrdinalIgnoreCase)));
}
