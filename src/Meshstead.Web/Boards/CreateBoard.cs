using Marten;
using Meshstead.Boards;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Boards;

public sealed record CreateBoard(string Name, string? Description = null, Guid? RoomId = null);

public sealed record BoardCreatedResponse(BoardSummaryView Board) : CreationResponse($"/api/boards/{Board.Id}");

public static class CreateBoardEndpoint
{
    public sealed record PreparedCreate(WorkBoard Board);

    public static async Task<(ProblemDetails, PreparedCreate?)> LoadAsync(
        CreateBoard cmd,
        [NotBody] Person caller,
        IQuerySession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (cmd is null || string.IsNullOrWhiteSpace(cmd.Name))
            return (Refusals.BadRequest("Board name is required."), null);

        var name = cmd.Name.Trim();
        if (name.Length > WorkBoard.MaxNameChars)
            return (Refusals.BadRequest($"Board name must be 1 to {WorkBoard.MaxNameChars} characters."), null);

        var description = cmd.Description?.Trim() ?? "";
        if (description.Length > WorkBoard.MaxDescriptionChars)
            return (Refusals.BadRequest($"Board description can be at most {WorkBoard.MaxDescriptionChars} characters."), null);

        var scope = Scope.Org(new OrgId(caller.OrgId));
        if (cmd.RoomId is { } roomId)
        {
            var room = await session.LoadAsync<Room>(roomId, ct);
            if (room is null || room.OrgId != caller.OrgId || room.Kind != RoomKind.Shared || room.Gone || !room.People.Contains(caller.Id))
                return (Refusals.NotFound(), null);
            if (room.Archived)
                return (Refusals.Conflict("This room is archived."), null);
            scope = Scope.Room(new RoomId(roomId));
        }

        var scopeText = scope.ToString();
        var key = WorkBoard.KeyFor(name);
        var duplicate = await session.Query<WorkBoard>()
            .AnyAsync(b => b.OrgId == caller.OrgId && b.Scope == scopeText && b.LiveNameKey == key && !b.Archived, ct);
        if (duplicate)
            return (Refusals.Conflict($"A board named “{name}” already exists in this scope."), null);

        var now = clock.GetUtcNow();
        var board = new WorkBoard
        {
            Id = Guid.NewGuid(),
            OrgId = caller.OrgId,
            Name = name,
            NameKey = key,
            LiveNameKey = key,
            Description = description,
            Scope = scopeText,
            RoomId = cmd.RoomId,
            NextCardNumber = 1,
            CreatedByKind = "Person",
            CreatedById = caller.Id.ToString(),
            CreatedByName = caller.DisplayName,
            CreatedAt = now,
            UpdatedAt = now,
        };
        return (WolverineContinue.NoProblems, new PreparedCreate(board));
    }

    [WolverinePost("/api/boards")]
    public static (BoardCreatedResponse, BoardChangedNotice) Post(
        CreateBoard cmd,
        [NotBody] Person caller,
        [NotBody] PreparedCreate prepared,
        IDocumentSession session)
    {
        session.Insert(prepared.Board);
        var b = prepared.Board;
        var counts = Enum.GetValues<CardColumn>().ToDictionary(c => c, _ => 0);
        return (
            new BoardCreatedResponse(new BoardSummaryView(
                b.Id, b.Name, b.Description, b.Scope, b.RoomId, counts, 0, BoardWorkflowSettingsView.Of(b), b.CreatedAt, b.UpdatedAt)),
            new BoardChangedNotice(b.OrgId, b.Id, BoardChangeKinds.BoardCreated));
    }
}
