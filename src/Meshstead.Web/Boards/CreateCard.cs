using Marten;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Delivery;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Admin;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Boards;

public sealed record CreateCard(
    string Title,
    string? Description = null,
    CardColumn Column = CardColumn.Backlog,
    CardPriority Priority = CardPriority.Medium,
    IReadOnlyList<string>? Labels = null,
    IReadOnlyList<string>? AcceptanceCriteria = null,
    string? AssigneeId = null,
    AssigneeKind? AssigneeKind = null);

public sealed record CardCreatedResponse(WorkCardView Card) : CreationResponse($"/api/boards/{Card.BoardId}/cards/{Card.Id}");

public static class CreateCardEndpoint
{
    public sealed record PreparedCard(WorkBoard Board, WorkCard Card);

    public static async Task<(ProblemDetails, PreparedCard?)> LoadAsync(
        Guid boardId,
        CreateCard cmd,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        BoardStore store,
        TimeProvider clock,
        CancellationToken ct)
    {
        var (problem, board) = await BoardAccess.LoadBoardAsync(boardId, caller, session, snapshots, ct);
        if (board is null)
            return (problem, null);

        if (cmd is null || string.IsNullOrWhiteSpace(cmd.Title))
            return (Refusals.BadRequest("Card title is required."), null);

        var title = cmd.Title.Trim();
        if (title.Length > WorkCard.MaxTitleChars)
            return (Refusals.BadRequest($"Card title must be 1 to {WorkCard.MaxTitleChars} characters."), null);

        var description = cmd.Description?.Trim() ?? "";
        if (description.Length > WorkCard.MaxDescriptionChars)
            return (Refusals.BadRequest($"Card description can be at most {WorkCard.MaxDescriptionChars} characters."), null);

        if (!Enum.IsDefined(cmd.Column))
            return (Refusals.BadRequest("Invalid column."), null);
        if (!Enum.IsDefined(cmd.Priority))
            return (Refusals.BadRequest("Invalid priority."), null);

        var (labels, labelErr) = BoardStore.NormalizeLabels(cmd.Labels);
        if (labelErr is not null)
            return (Refusals.BadRequest(labelErr), null);

        var (criteria, critErr) = BoardStore.BuildCriteria(cmd.AcceptanceCriteria);
        if (critErr is not null)
            return (Refusals.BadRequest(critErr), null);

        var kindStr = cmd.AssigneeKind?.ToString().ToLowerInvariant();
        var (assignee, assigneeErr) = await store.ResolveAssigneeAsync(caller.OrgId, cmd.AssigneeId, kindStr, ct);
        if (assigneeErr is not null)
            return (Refusals.BadRequest(assigneeErr), null);
        if (assignee is { Kind: AssigneeKind.Agent })
        {
            var agent = await session.LoadAsync<AgentDefinition>(assignee.Id, ct);
            if (agent is { OwnerPersonId: not null } && agent.OwnerPersonId != caller.Id)
                return (Refusals.BadRequest($"Agent '{assignee.Id}' was not found."), null);
            if (agent is { IsPersonalExternal: true })
                return (Refusals.BadRequest(RoomRules.PersonalExternalBoardRefusal), null);
        }

        var topCard = await session.Query<WorkCard>()
            .Where(c => c.BoardId == board.Id && c.Column == cmd.Column)
            .OrderByDescending(c => c.Position)
            .FirstOrDefaultAsync(ct);

        var now = clock.GetUtcNow();
        var number = board.NextCardNumber < 1 ? 1 : board.NextCardNumber;
        board.NextCardNumber = number + 1;
        board.UpdatedAt = now;

        var actor = CardActor.Person(caller.Id, caller.DisplayName);
        var card = new WorkCard
        {
            Id = Guid.NewGuid(),
            OrgId = board.OrgId,
            BoardId = board.Id,
            Number = number,
            Title = title,
            Description = description,
            Column = cmd.Column,
            Position = (topCard?.Position ?? -1) + 1,
            Priority = cmd.Priority,
            Labels = labels,
            AcceptanceCriteria = criteria,
            Assignee = assignee,
            CreatedByKind = actor.Kind,
            CreatedById = actor.Id,
            CreatedByName = actor.DisplayName,
            CreatedAt = now,
            UpdatedAt = now,
        };
        card.RecordAudit("created", actor, $"Created #{number} in {cmd.Column}", now);
        if (assignee is not null)
            card.RecordAudit("assigned", actor, $"Assigned to {assignee.DisplayName} ({assignee.Kind.ToString().ToLowerInvariant()})", now);

        return (WolverineContinue.NoProblems, new PreparedCard(board, card));
    }

    [WolverinePost("/api/boards/{boardId:guid}/cards")]
    public static (CardCreatedResponse, OutgoingMessages) Post(
        Guid boardId,
        CreateCard cmd,
        [NotBody] Person caller,
        [NotBody] PreparedCard prepared,
        IDocumentSession session)
    {
        session.Update(prepared.Board);
        session.Insert(prepared.Card);
        var cascade = new OutgoingMessages
        {
            new BoardChangedNotice(prepared.Board.OrgId, prepared.Board.Id, BoardChangeKinds.CardCreated, prepared.Card.Id),
        };
        if (prepared.Board.AutoDispatch
            && prepared.Card.Column == CardColumn.Ready
            && (prepared.Card.Assignee?.Kind == AssigneeKind.Agent || !string.IsNullOrWhiteSpace(prepared.Board.CoordinatorAgentId)))
        {
            cascade.Add(new DispatchCard(prepared.Card.Id, prepared.Board.Id, caller.Id, Manual: false));
        }
        if (BoardStore.TryParsePersonAssignee(prepared.Card.Assignee, out var assigneePersonId) && assigneePersonId != caller.Id)
        {
            cascade.Add(new RequestBoardCardDelivery(
                prepared.Card.OrgId,
                prepared.Board.Id,
                prepared.Card.Id,
                assigneePersonId,
                caller.Id.ToString(),
                caller.DisplayName,
                DeliveryKind.BoardCardAssigned,
                $"board-assign:{prepared.Card.Id:N}:{prepared.Card.CreatedAt.ToUnixTimeMilliseconds()}:{assigneePersonId:N}",
                prepared.Card.Title,
                prepared.Card.Number,
                $"{prepared.Board.Name}: {prepared.Card.Title}"));
        }
        return (new CardCreatedResponse(WorkCardView.Of(prepared.Card)), cascade);
    }
}
