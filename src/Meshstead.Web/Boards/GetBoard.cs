using Marten;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Boards;

public static class GetBoardEndpoint
{
    public sealed record LoadedBoardDetail(
        WorkBoard Board,
        IReadOnlyList<WorkCard> Cards,
        IReadOnlyDictionary<Guid, List<WorkCardCommentRecord>> CommentsByCard,
        IReadOnlyList<AssigneeOptionView> Assignees);

    public static async Task<(ProblemDetails, LoadedBoardDetail?)> LoadAsync(
        Guid boardId,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, board) = await BoardAccess.LoadBoardAsync(boardId, caller, session, snapshots, ct);
        if (board is null)
            return (problem, null);

        var cards = await session.Query<WorkCard>()
            .Where(c => c.OrgId == caller.OrgId && c.BoardId == board.Id)
            .ToListAsync(ct);

        var commentsByCard = await BoardStore.LoadCommentsForBoardAsync(session, caller.OrgId, board.Id, ct);

        var agents = await session.Query<AgentDefinition>().Where(a => a.OrgId == caller.OrgId && a.ArchivedAt == null).ToListAsync(ct);
        var people = await session.Query<Person>().Where(p => p.OrgId == caller.OrgId && p.DisabledAt == null).ToListAsync(ct);

        var assignees = agents
            .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(a => new AssigneeOptionView(AssigneeKind.Agent, a.Id, a.DisplayName))
            .Concat(people
                .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(p => new AssigneeOptionView(AssigneeKind.Person, p.Id.ToString(), p.DisplayName)))
            .ToList();

        return (WolverineContinue.NoProblems, new LoadedBoardDetail(
            board,
            [.. cards.OrderBy(c => c.Column).ThenBy(c => c.Position).ThenBy(c => c.Number)],
            commentsByCard,
            assignees));
    }

    [WolverineGet("/api/boards/{boardId:guid}")]
    public static BoardDetailView Get([NotBody] Person caller, [NotBody] LoadedBoardDetail loaded)
    {
        var b = loaded.Board;
        return new BoardDetailView(
            b.Id,
            b.Name,
            b.Description,
            b.Scope,
            b.RoomId,
            BoardWorkflowSettingsView.Of(b),
            [.. loaded.Cards.Select(c => WorkCardView.Of(c, loaded.CommentsByCard.TryGetValue(c.Id, out var list) ? list : []))],
            loaded.Assignees,
            b.CreatedAt,
            b.UpdatedAt);
    }
}
