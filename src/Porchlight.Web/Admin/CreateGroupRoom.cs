using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Porchlight.Rooms;
using Porchlight.Web.Auth;
using Porchlight.Web.Chat;
using Porchlight.Web.Setup;
using Wolverine.Http;

namespace Porchlight.Web.Admin;

public sealed record CreateGroupRoom(string Name, List<Guid>? People, List<string>? Agents);

public static class CreateGroupRoomEndpoint
{
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/rooms")]
    public static async Task<IResult> Post(CreateGroupRoom cmd, ClaimsPrincipal user, IDocumentSession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (Names.Invalid(cmd.Name)) return Results.Problem(statusCode: 400, title: "A room name is required (up to 100 characters).");

        var people = (cmd.People ?? []).Distinct().ToList();
        var agents = (cmd.Agents ?? []).Distinct().ToList();
        var problem = await RoomRules.CheckPeopleAsync(session, caller.CircleId, people, ct)
            ?? await RoomRules.CheckAgentsAsync(session, caller.CircleId, agents, ct);
        if (problem is not null) return Results.Problem(statusCode: 400, title: problem);

        var room = new Room
        {
            Id = Guid.NewGuid(),
            CircleId = caller.CircleId,
            Kind = RoomKind.Group,
            Name = cmd.Name.Trim(),
            People = people,
            Agents = agents,
        };
        session.Insert(room);
        return Results.Created($"/api/rooms/{room.Id}", new RoomCreated(room.Id));
    }
}
