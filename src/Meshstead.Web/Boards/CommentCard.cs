using Marten;
using Meshstead.Boards;
using Meshstead.Delivery;
using Meshstead.Messages;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Boards;

public sealed record CommentCard(string Body, bool NotifyAssignee = true);

public static class CommentCardEndpoint
{
    public sealed record LoadedComment(
        WorkBoard Board,
        WorkCard Card,
        IReadOnlyList<WorkCardCommentRecord> Comments,
        IReadOnlyList<Person> OrgPeople);

    public static async Task<(ProblemDetails, LoadedComment?)> LoadAsync(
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
        var orgPeople = await session.Query<Person>()
            .Where(p => p.OrgId == caller.OrgId && p.DisabledAt == null)
            .ToListAsync(ct);

        return (WolverineContinue.NoProblems, new LoadedComment(board, card, comments, orgPeople));
    }

    public static ProblemDetails Validate(
        CommentCard cmd,
        [NotBody] LoadedComment loaded)
    {
        if (cmd is null || string.IsNullOrWhiteSpace(cmd.Body))
            return Refusals.BadRequest("Comment body is required.");

        var err = BoardStore.ValidateComment(loaded.Card, cmd.Body);
        return err is null ? WolverineContinue.NoProblems : Refusals.BadRequest(err);
    }

    [WolverinePost("/api/boards/{boardId:guid}/cards/{cardId:guid}/comments")]
    public static (WorkCardView, IEnumerable<IMartenOp>, OutgoingMessages) Post(
        Guid boardId,
        Guid cardId,
        CommentCard cmd,
        [NotBody] Person caller,
        [NotBody] LoadedComment loaded,
        TimeProvider clock)
    {
        var card = loaded.Card;
        var board = loaded.Board;
        var (comment, err) = BoardStore.CreateComment(
            card,
            cmd.Body,
            CardActor.Person(caller.Id, caller.DisplayName),
            clock.GetUtcNow());
        if (err is not null || comment is null)
            throw new InvalidOperationException(err ?? "Comment validation failed after Validate.");

        var cascade = new OutgoingMessages
        {
            new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardCommented, card.Id),
        };
        if (cmd.NotifyAssignee
            && card.Column != CardColumn.Done
            && (card.Assignee?.Kind == AssigneeKind.Agent || !string.IsNullOrWhiteSpace(board.CoordinatorAgentId)))
        {
            cascade.Add(new CardCommentAdded(card.Id, board.Id, caller.Id, caller.DisplayName, comment.Id, comment.Body));
        }

        var recipients = new HashSet<Guid>();
        if (cmd.NotifyAssignee
            && BoardStore.TryParsePersonAssignee(card.Assignee, out var assigneePid)
            && assigneePid != caller.Id)
        {
            recipients.Add(assigneePid);
        }
        foreach (var mentionedPid in BoardStore.FindMentionedPeople(comment.Body, loaded.OrgPeople, excludePersonId: caller.Id))
            recipients.Add(mentionedPid);

        foreach (var recipientPid in recipients)
        {
            cascade.Add(new RequestBoardCardDelivery(
                card.OrgId,
                board.Id,
                card.Id,
                recipientPid,
                caller.Id.ToString(),
                caller.DisplayName,
                DeliveryKind.BoardCardCommented,
                $"board-comment:{card.Id:N}:{comment.Id:N}:{recipientPid:N}",
                card.Title,
                card.Number,
                comment.Body));
        }

        IMartenOp[] ops = [MartenOps.Insert(comment), MartenOps.Update(card)];
        return (WorkCardView.Of(card, [.. loaded.Comments, comment]), ops, cascade);
    }
}
