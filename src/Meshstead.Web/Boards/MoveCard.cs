using Marten;
using Meshstead.Boards;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Boards;

public sealed record MoveCard(CardColumn Column, int? Position = null, string? Reason = null);

public static class MoveCardEndpoint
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
        MoveCard cmd,
        [NotBody] WorkCard card,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        if (cmd is null || !Enum.IsDefined(cmd.Column))
            return Refusals.BadRequest("Invalid column.");

        var err = BoardStore.ApplyMove(
            card,
            cmd.Column,
            cmd.Position,
            cmd.Reason,
            CardActor.Person(caller.Id, caller.DisplayName),
            clock.GetUtcNow());
        return err is null ? WolverineContinue.NoProblems : Refusals.BadRequest(err);
    }

    [WolverinePost("/api/boards/{boardId:guid}/cards/{cardId:guid}/move")]
    public static (WorkCardView, Update<WorkCard>, BoardChangedNotice) Post(
        Guid boardId,
        Guid cardId,
        MoveCard cmd,
        [NotBody] Person caller,
        [NotBody] WorkCard card) =>
        (WorkCardView.Of(card), Storage.Update(card), new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardMoved, card.Id));
}
