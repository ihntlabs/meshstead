using Marten;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Wolverine.Http;

namespace Meshstead.Web.Boards;

public static class ListBoardsEndpoint
{
    public static async Task<BoardListResponse> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var visibleBoards = await BoardStore.VisibleBoardsForPersonAsync(session, snapshots, caller.OrgId, new PersonId(caller.Id), includeArchived: false, ct);
        var boardIds = visibleBoards.Select(b => b.Id).ToArray();

        var cards = boardIds.Length == 0
            ? []
            : await session.Query<WorkCard>()
                .Where(c => c.OrgId == caller.OrgId && boardIds.Contains(c.BoardId))
                .ToListAsync(ct);

        var cardsByBoard = cards.ToLookup(c => c.BoardId);
        var summaries = visibleBoards.Select(b =>
        {
            var bCards = cardsByBoard[b.Id].ToList();
            var counts = Enum.GetValues<CardColumn>()
                .ToDictionary(col => col, col => bCards.Count(c => c.Column == col));
            return new BoardSummaryView(
                b.Id,
                b.Name,
                b.Description,
                b.Scope,
                b.RoomId,
                counts,
                bCards.Count,
                BoardWorkflowSettingsView.Of(b),
                b.CreatedAt,
                b.UpdatedAt);
        }).ToList();

        var agents = await session.Query<AgentDefinition>().Where(a => a.OrgId == caller.OrgId).ToListAsync(ct);
        var people = await session.Query<Person>().Where(p => p.OrgId == caller.OrgId).ToListAsync(ct);
        var rooms = await session.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.Kind == RoomKind.Shared && !r.Archived && r.DeletingAt == null)
            .ToListAsync(ct);

        var assignees = agents
            .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(a => new AssigneeOptionView(AssigneeKind.Agent, a.Id, a.DisplayName))
            .Concat(people
                .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(p => new AssigneeOptionView(AssigneeKind.Person, p.Id.ToString(), p.DisplayName)))
            .ToList();

        var sharedRooms = rooms
            .Where(r => r.People.Contains(caller.Id))
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Select(r => new BoardRoomOptionView(r.Id, r.Name))
            .ToList();

        return new BoardListResponse(summaries, assignees, sharedRooms);
    }

    [WolverineGet("/api/boards")]
    public static BoardListResponse Get([NotBody] Person caller, [NotBody] BoardListResponse data) => data;
}
