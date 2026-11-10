using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Porchlight.Agents;
using Porchlight.Circles;
using Porchlight.Rooms;
using Porchlight.Web.Auth;
using Porchlight.Web.Chat;
using Porchlight.Web.Setup;
using Wolverine;
using Wolverine.Http;

namespace Porchlight.Web.Admin;

/// <summary>The JSON array body of PUT /api/rooms/{id}/people. A named type so it binds as the body, not the query string.</summary>
public sealed class RoomPeople : List<Guid>;

public sealed record CreateGroupRoom(string Name, List<Guid>? People, List<string>? Agents, string? DefaultAgent);

internal static class RoomRules
{
    public static async Task<string?> CheckPeopleAsync(IQuerySession session, Guid circleId, IReadOnlyCollection<Guid> people, CancellationToken ct)
    {
        var known = await session.Query<Person>().Where(p => p.CircleId == circleId).Select(p => p.Id).ToListAsync(ct);
        return people.All(known.Contains) ? null : "Every person must be in this circle.";
    }

    public static async Task<string?> CheckAgentsAsync(IQuerySession session, Guid circleId, IReadOnlyCollection<string> agents, string? defaultAgent, CancellationToken ct)
    {
        var known = await session.Query<AgentDefinition>().Where(a => a.CircleId == circleId).Select(a => a.Id).ToListAsync(ct);
        if (!agents.All(known.Contains)) return "Every agent must exist in this circle.";
        if (!string.IsNullOrEmpty(defaultAgent) && !agents.Contains(defaultAgent)) return "The default agent must be one of the room's agents.";
        return null;
    }
}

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
            ?? await RoomRules.CheckAgentsAsync(session, caller.CircleId, agents, cmd.DefaultAgent, ct);
        if (problem is not null) return Results.Problem(statusCode: 400, title: problem);

        var room = new Room
        {
            Id = Guid.NewGuid(),
            CircleId = caller.CircleId,
            Kind = RoomKind.Group,
            Name = cmd.Name.Trim(),
            People = people,
            Agents = agents,
            DefaultAgent = cmd.DefaultAgent ?? "",
        };
        session.Insert(room);
        return Results.Created($"/api/rooms/{room.Id}", new RoomCreated(room.Id));
    }
}

public static class SetRoomPeopleEndpoint
{
    /// <summary>Replaces a group room's people. Removed people lose the room's history at once.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/rooms/{roomId}/people")]
    public static async Task<(IResult, OutgoingMessages)> Put(Guid roomId, RoomPeople people, ClaimsPrincipal user, IDocumentSession session, CancellationToken ct)
    {
        var none = new OutgoingMessages();
        var caller = await session.LoadCallerAsync(user, ct);
        var room = await session.LoadAsync<Room>(roomId, ct);
        if (room is null || room.CircleId != caller.CircleId) return (Results.NotFound(), none);
        if (room.Kind != RoomKind.Group) return (Results.Problem(statusCode: 400, title: "A private room's people can't be changed."), none);

        var next = people.Distinct().ToList();
        if (await RoomRules.CheckPeopleAsync(session, caller.CircleId, next, ct) is { } problem)
            return (Results.Problem(statusCode: 400, title: problem), none);

        var removed = room.People.Except(next).ToList();
        room.People = next;
        session.Store(room);

        var cascade = new OutgoingMessages();
        if (removed.Count > 0) cascade.Add(new RoomPeopleChanged(room.Id, removed));
        return (Results.NoContent(), cascade);
    }
}
