using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Lists;

public sealed record CreateListInput(string Name, string Scope = "person", Guid? RoomId = null);

public sealed record ListCreatedResponse(SharedListDetailView List) : CreationResponse($"/api/lists/{List.Id}");

public static class CreateListEndpoint
{
    public sealed record PreparedCreate(SharedList List, Room? Room);

    public static async Task<(ProblemDetails, PreparedCreate?)> LoadAsync(
        CreateListInput cmd,
        [NotBody] Person caller,
        IQuerySession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (cmd is null || string.IsNullOrWhiteSpace(cmd.Name))
            return (Refusals.BadRequest("List name is required."), null);

        var name = cmd.Name.Trim();
        if (name.Length > ListStore.MaxNameChars)
            return (Refusals.BadRequest($"A list name can be at most {ListStore.MaxNameChars} characters."), null);

        var scopeKind = (cmd.Scope ?? "person").Trim().ToLowerInvariant();
        Scope scope;
        Room? room = null;
        if (scopeKind == "person")
        {
            scope = Scope.Person(new PersonId(caller.Id));
        }
        else if (scopeKind == "room")
        {
            if (cmd.RoomId is not { } roomId)
                return (Refusals.BadRequest("Select a room for a room list."), null);
            room = await session.LoadAsync<Room>(roomId, ct);
            if (room is null || room.OrgId != caller.OrgId || room.Kind != RoomKind.Shared || room.Gone || !room.People.Contains(caller.Id))
                return (Refusals.NotFound(), null);
            if (room.Archived)
                return (Refusals.Conflict("This room is archived."), null);
            scope = Scope.Room(new RoomId(roomId));
        }
        else
        {
            return (Refusals.BadRequest("Scope must be 'person' or 'room'."), null);
        }

        var scopeText = scope.ToString();
        var key = ListStore.KeyFor(name);
        if (await ListStore.NameExistsInScopeAsync(session, caller.OrgId, scopeText, key, excludeListId: null, ct))
            return (Refusals.Conflict($"A list named “{name}” already exists in this scope."), null);

        var list = new SharedList
        {
            Id = Guid.NewGuid(),
            OrgId = caller.OrgId,
            Name = name,
            NameKey = key,
            Scope = scopeText,
            UpdatedAt = clock.GetUtcNow(),
        };
        return (WolverineContinue.NoProblems, new PreparedCreate(list, room));
    }

    [WolverinePost("/api/lists")]
    public static (ListCreatedResponse, Insert<SharedList>, ListChangedNotice) Post(
        CreateListInput cmd,
        [NotBody] Person caller,
        [NotBody] PreparedCreate prepared)
    {
        var detail = ListViewSupport.ToDetail(prepared.List, prepared.Room, new Dictionary<Guid, string>());
        return (
            new ListCreatedResponse(detail),
            Storage.Insert(prepared.List),
            new ListChangedNotice(prepared.List.OrgId, prepared.List.Id, ListChangeKinds.Created));
    }
}
