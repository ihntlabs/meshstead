using Marten;
using Meshstead.Boards;
using Meshstead.Messages;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Boards;

public sealed record MoveCard(CardColumn Column, int? Position = null, string? Reason = null);

public static class MoveCardEndpoint
{
    public sealed record LoadedMove(
        WorkBoard Board,
        WorkCard Card,
        IReadOnlyList<WorkCard> TargetSiblings,
        IReadOnlyList<WorkCardCommentRecord> Comments);

    public static async Task<(ProblemDetails, LoadedMove?)> LoadAsync(
        Guid boardId,
        Guid cardId,
        MoveCard cmd,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, board, card) = await BoardAccess.LoadCardAsync(boardId, cardId, caller, session, snapshots, ct);
        if (board is null || card is null)
            return (problem, null);

        IReadOnlyList<WorkCard> siblings = cmd is not null && Enum.IsDefined(cmd.Column)
            ? await session.Query<WorkCard>()
                .Where(c => c.BoardId == board.Id && c.Column == cmd.Column && c.Id != card.Id)
                .ToListAsync(ct)
            : [];

        var comments = await BoardStore.LoadCommentsForCardAsync(session, card.Id, ct);
        return (WolverineContinue.NoProblems, new LoadedMove(board, card, siblings, comments));
    }

    public static ProblemDetails Validate(
        MoveCard cmd,
        [NotBody] LoadedMove loaded,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        if (cmd is null || !Enum.IsDefined(cmd.Column))
            return Refusals.BadRequest("Invalid column.");

        var err = BoardStore.ApplyMove(
            loaded.Card,
            cmd.Column,
            cmd.Position,
            cmd.Reason,
            CardActor.Person(caller.Id, caller.DisplayName),
            clock.GetUtcNow());
        return err is null ? WolverineContinue.NoProblems : Refusals.BadRequest(err);
    }

    [WolverinePost("/api/boards/{boardId:guid}/cards/{cardId:guid}/move")]
    public static (WorkCardView, IEnumerable<IMartenOp>, OutgoingMessages) Post(
        Guid boardId,
        Guid cardId,
        MoveCard cmd,
        [NotBody] Person caller,
        [NotBody] LoadedMove loaded)
    {
        var card = loaded.Card;
        var board = loaded.Board;
        var changedCards = BoardStore.ReorderColumnCards(card, loaded.TargetSiblings, cmd.Position);
        var ops = changedCards.Select(c => (IMartenOp)MartenOps.Update(c)).ToList();

        var cascade = new OutgoingMessages
        {
            new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardMoved, card.Id),
        };

        if (card.Column is CardColumn.Done or CardColumn.Backlog or CardColumn.Blocked)
        {
            cascade.Add(new CardManuallyMoved(card.Id, card.Column.ToString()));
        }
        else if (board.AutoDispatch
            && ((card.Column == CardColumn.Ready && (card.Assignee?.Kind == AssigneeKind.Agent || !string.IsNullOrWhiteSpace(board.CoordinatorAgentId)))
                || (card.Column == CardColumn.InReview && !string.IsNullOrWhiteSpace(board.ReviewerAgentId))))
        {
            cascade.Add(new DispatchCard(card.Id, card.BoardId, caller.Id, Manual: false));
        }

        return (WorkCardView.Of(card, loaded.Comments), ops, cascade);
    }
}
