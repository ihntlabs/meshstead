using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Meshstead.Web.Setup;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record CreateSharedRoom(string Name, List<Guid>? People, List<string>? Agents);

public static class CreateSharedRoomEndpoint
{
    /// <summary>
    /// Any member or admin creates a shared room and owns it; a guest may not (403). The creator is joined first, whether
    /// or not they listed themselves, then everyone listed.
    /// </summary>
    [WolverinePost("/api/rooms")]
    public static async Task<IResult> Post(CreateSharedRoom cmd, ClaimsPrincipal user, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (caller.Role == OrgRole.Guest) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (Names.Invalid(cmd.Name)) return Results.Problem(statusCode: 400, title: "A room name is required (up to 100 characters).");

        var people = (cmd.People ?? []).Distinct().ToList();
        var agents = (cmd.Agents ?? []).Distinct().ToList();
        var problem = await RoomRules.CheckPeopleAsync(session, caller.OrgId, people, ct)
            ?? await RoomRules.CheckAgentsAsync(session, caller.OrgId, agents, ct);
        if (problem is not null) return Results.Problem(statusCode: 400, title: problem);

        var now = clock.GetUtcNow();
        var room = new Room
        {
            Id = Guid.NewGuid(),
            OrgId = caller.OrgId,
            Kind = RoomKind.Shared,
            Name = cmd.Name.Trim(),
            Agents = agents,
            Owner = caller.Id,
        };
        RoomOwnership.Join(room, caller.Id, now);
        foreach (var person in people) RoomOwnership.Join(room, person, now);
        session.Insert(room);
        RoomRecords.Note(session, room, RoomEventKind.Created, caller.Id, null, now);
        return Results.Created($"/api/rooms/{room.Id}", new RoomCreated(room.Id));
    }
}
