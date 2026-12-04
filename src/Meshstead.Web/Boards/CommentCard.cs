using Marten;
using Meshstead.Boards;
using Meshstead.Messages;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Boards;

public sealed record CommentCard(string Body, bool NotifyAssignee = true);

public static class CommentCardEndpoint
{
    public sealed record LoadedComment(WorkBoard Board, WorkCard Card);

    public static async Task<(ProblemDetails, LoadedComment?)> LoadAsync(
        Guid boardId,
        Guid cardId,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, board, card) = await BoardAccess.LoadCardAsync(boardId, cardId, caller, session, snapshots, ct);
        return board is null || card is null ? (problem, null) : (WolverineContinue.NoProblems, new LoadedComment(board, card));
    }

    public static ProblemDetails Validate(
        CommentCard cmd,
        [NotBody] LoadedComment loaded,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        if (cmd is null || string.IsNullOrWhiteSpace(cmd.Body))
            return Refusals.BadRequest("Comment body is required.");

        var err = BoardStore.ApplyComment(
            loaded.Card,
            cmd.Body,
            CardActor.Person(caller.Id, caller.DisplayName),
            clock.GetUtcNow());
        return err is null ? WolverineContinue.NoProblems : Refusals.BadRequest(err);
    }

    [WolverinePost("/api/boards/{boardId:guid}/cards/{cardId:guid}/comments")]
    public static (WorkCardView, Update<WorkCard>, OutgoingMessages) Post(
        Guid boardId,
        Guid cardId,
        CommentCard cmd,
        [NotBody] Person caller,
        [NotBody] LoadedComment loaded)
    {
        var card = loaded.Card;
        var board = loaded.Board;
        var cascade = new OutgoingMessages
        {
            new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardCommented, card.Id),
        };
        if (cmd.NotifyAssignee
            && card.Column != CardColumn.Done
            && (card.Assignee?.Kind == AssigneeKind.Agent || !string.IsNullOrWhiteSpace(board.CoordinatorAgentId)))
        {
            var comment = card.Comments[^1];
            cascade.Add(new CardCommentAdded(card.Id, board.Id, caller.Id, caller.DisplayName, comment.Id, comment.Body));
        }
        return (WorkCardView.Of(card), Storage.Update(card), cascade);
    }
}
