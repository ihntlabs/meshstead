using Marten;
using Meshstead.Boards;
using Meshstead.Messages;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Boards;

public static class DispatchCardEndpoint
{
    public sealed record LoadedDispatch(
        WorkBoard Board,
        WorkCard Card,
        IReadOnlyList<WorkCardCommentRecord> Comments);

    public static async Task<(ProblemDetails, LoadedDispatch?)> LoadAsync(
        Guid boardId,
        Guid cardId,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, board, card) = await BoardAccess.LoadCardAsync(boardId, cardId, caller, session, snapshots, ct);
        if (board is null || card is null)
            return (problem, null);
        var comments = await BoardStore.LoadCommentsForCardAsync(session, card.Id, ct);
        return (WolverineContinue.NoProblems, new LoadedDispatch(board, card, comments));
    }

    public static ProblemDetails Validate([NotBody] LoadedDispatch loaded)
    {
        var card = loaded.Card;
        if (card.Column == CardColumn.Done)
            return Refusals.Conflict("Cannot dispatch a card that is already Done.");
        if (card.Assignee is not { Kind: AssigneeKind.Agent } && string.IsNullOrWhiteSpace(loaded.Board.CoordinatorAgentId))
            return Refusals.BadRequest("Assign the card to an agent before dispatching.");
        if (card.DispatchStatus == CardDispatchStatus.Running && card.ActiveDispatchTurnId is not null)
            return Refusals.Conflict("This card is already running.");
        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/boards/{boardId:guid}/cards/{cardId:guid}/dispatch")]
    public static (WorkCardView, Update<WorkCard>, OutgoingMessages) Post(
        Guid boardId,
        Guid cardId,
        [NotBody] Person caller,
        [NotBody] LoadedDispatch loaded,
        TimeProvider clock)
    {
        var card = loaded.Card;
        var targetName = card.Assignee?.DisplayName ?? loaded.Board.CoordinatorAgentId ?? "agent";
        card.DispatchStatus = CardDispatchStatus.Queued;
        card.LastDispatchSummary = $"Queued for {targetName}";
        card.UpdatedAt = clock.GetUtcNow();

        var cascade = new OutgoingMessages
        {
            new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardUpdated, card.Id),
            new DispatchCard(card.Id, card.BoardId, caller.Id, Manual: true),
        };
        return (WorkCardView.Of(card, loaded.Comments), Storage.Update(card), cascade);
    }
}
