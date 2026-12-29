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
    public sealed record CreateCardInput(
        WorkBoard Board,
        string Title,
        string Description,
        CardColumn Column,
        CardPriority Priority,
        List<string> Labels,
        List<AcceptanceCriterion> Criteria,
        CardAssignee? Assignee);

    public static async Task<(ProblemDetails, CreateCardInput?)> LoadAsync(
        Guid boardId,
        CreateCard cmd,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        BoardStore store,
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

        return (WolverineContinue.NoProblems, new CreateCardInput(board, title, description, cmd.Column, cmd.Priority, labels, criteria, assignee));
    }

    [WolverinePost("/api/boards/{boardId:guid}/cards")]
    public static async Task<(CardCreatedResponse, OutgoingMessages)> Post(
        Guid boardId,
        CreateCard cmd,
        [NotBody] Person caller,
        [NotBody] CreateCardInput input,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var topCard = await session.Query<WorkCard>()
            .Where(c => c.BoardId == input.Board.Id && c.Column == input.Column)
            .OrderByDescending(c => c.Position)
            .FirstOrDefaultAsync(ct);

        var actor = CardActor.Person(caller.Id, caller.DisplayName);
        var card = BoardStore.AllocateNewCard(
            input.Board,
            input.Title,
            input.Description,
            input.Column,
            topCard?.Position,
            input.Priority,
            input.Labels,
            input.Criteria,
            input.Assignee,
            linkedThreadId: null,
            actor,
            clock.GetUtcNow());

        session.Update(input.Board);
        session.Insert(card);
        var cascade = new OutgoingMessages
        {
            new BoardChangedNotice(input.Board.OrgId, input.Board.Id, BoardChangeKinds.CardCreated, card.Id),
        };
        if (input.Board.AutoDispatch
            && card.Column == CardColumn.Ready
            && (card.Assignee?.Kind == AssigneeKind.Agent || !string.IsNullOrWhiteSpace(input.Board.CoordinatorAgentId)))
        {
            cascade.Add(new DispatchCard(card.Id, input.Board.Id, caller.Id, Manual: false));
        }
        if (BoardStore.TryParsePersonAssignee(card.Assignee, out var assigneePersonId) && assigneePersonId != caller.Id)
        {
            cascade.Add(new RequestBoardCardDelivery(
                card.OrgId,
                input.Board.Id,
                card.Id,
                assigneePersonId,
                caller.Id.ToString(),
                caller.DisplayName,
                DeliveryKind.BoardCardAssigned,
                $"board-assign:{card.Id:N}:{card.CreatedAt.ToUnixTimeMilliseconds()}:{assigneePersonId:N}",
                card.Title,
                card.Number,
                $"{input.Board.Name}: {card.Title}"));
        }
        return (new CardCreatedResponse(WorkCardView.Of(card, [])), cascade);
    }
}
