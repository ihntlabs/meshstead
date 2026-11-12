using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Meshstead.Web.Setup;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record CreateSharedRoom(string Name, List<Guid>? People, List<string>? Agents);

public static class CreateSharedRoomEndpoint
{
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/rooms")]
    public static async Task<IResult> Post(CreateSharedRoom cmd, ClaimsPrincipal user, IDocumentSession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (Names.Invalid(cmd.Name)) return Results.Problem(statusCode: 400, title: "A room name is required (up to 100 characters).");

        var people = (cmd.People ?? []).Distinct().ToList();
        var agents = (cmd.Agents ?? []).Distinct().ToList();
        var problem = await RoomRules.CheckPeopleAsync(session, caller.OrgId, people, ct)
            ?? await RoomRules.CheckAgentsAsync(session, caller.OrgId, agents, ct);
        if (problem is not null) return Results.Problem(statusCode: 400, title: problem);

        var room = new Room
        {
            Id = Guid.NewGuid(),
            OrgId = caller.OrgId,
            Kind = RoomKind.Shared,
            Name = cmd.Name.Trim(),
            People = people,
            Agents = agents,
        };
        session.Insert(room);
        return Results.Created($"/api/rooms/{room.Id}", new RoomCreated(room.Id));
    }
}
