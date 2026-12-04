using Marten;
using Meshstead.Boards;
using Meshstead.Messages;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Boards;

public sealed record CommentCard(string Body);

public static class CommentCardEndpoint
{
    public static async Task<(ProblemDetails, WorkCard?)> LoadAsync(
        Guid boardId,
        Guid cardId,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, _, card) = await BoardAccess.LoadCardAsync(boardId, cardId, caller, session, snapshots, ct);
        return (problem, card);
    }

    public static ProblemDetails Validate(
        CommentCard cmd,
        [NotBody] WorkCard card,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        if (cmd is null || string.IsNullOrWhiteSpace(cmd.Body))
            return Refusals.BadRequest("Comment body is required.");

        var err = BoardStore.ApplyComment(
            card,
            cmd.Body,
            CardActor.Person(caller.Id, caller.DisplayName),
            clock.GetUtcNow());
        return err is null ? WolverineContinue.NoProblems : Refusals.BadRequest(err);
    }

    [WolverinePost("/api/boards/{boardId:guid}/cards/{cardId:guid}/comments")]
    public static (WorkCardView, Update<WorkCard>, BoardChangedNotice) Post(
        Guid boardId,
        Guid cardId,
        CommentCard cmd,
        [NotBody] Person caller,
        [NotBody] WorkCard card) =>
        (WorkCardView.Of(card), Storage.Update(card), new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardCommented, card.Id));
}
