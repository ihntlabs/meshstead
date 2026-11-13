using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Meshstead.Web.Setup;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record CreateSharedRoom(string Name, List<Guid>? People, List<string>? Agents);

public static class CreateSharedRoomEndpoint
{
    /// <summary>The same refusal as a rename's: one rule for a room's name.</summary>
    public const string NameTitle = RenameRoomEndpoint.NameTitle;

    /// <summary>The caller. There is no room to gate: a refusal is <see cref="ValidateAsync"/>'s.</summary>
    public static Task<Person> LoadAsync(ClaimsPrincipal user, IQuerySession session, CancellationToken ct) =>
        session.LoadCallerAsync(user, ct);

    /// <summary>
    /// In this order: an empty 403 for a guest, before anything is read; 400 for a blank or over-long name; 400 for a person
    /// or an agent that is not in the caller's org.
    /// </summary>
    public static async Task<IResult> ValidateAsync(CreateSharedRoom cmd, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        if (caller.Role == OrgRole.Guest) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (Names.Invalid(cmd.Name)) return Results.Problem(statusCode: 400, title: NameTitle);

        var people = (cmd.People ?? []).Distinct().ToList();
        var agents = (cmd.Agents ?? []).Distinct().ToList();
        var problem = await RoomRules.CheckPeopleAsync(session, caller.OrgId, people, ct)
            ?? await RoomRules.CheckAgentsAsync(session, caller.OrgId, agents, ct);
        return problem is null ? WolverineContinue.Result() : Results.Problem(statusCode: 400, title: problem);
    }

    /// <summary>
    /// Any member or admin creates a shared room and owns it (a guest may not: <see cref="ValidateAsync"/>). The creator is
    /// joined first, whether or not they listed themselves, then everyone listed. Inserted with its <see cref="RoomEventKind.Created"/>
    /// audit in the endpoint's one commit. 201 with the new room's location and <see cref="RoomCreated"/> (so not a
    /// <c>CreationResponse</c>, which would add a <c>url</c>).
    /// </summary>
    [WolverinePost("/api/rooms")]
    public static (IResult, RoomChange) Post(CreateSharedRoom cmd, [NotBody] Person caller, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var room = new Room
        {
            Id = Guid.NewGuid(),
            OrgId = caller.OrgId,
            Kind = RoomKind.Shared,
            Name = cmd.Name.Trim(),
            Agents = (cmd.Agents ?? []).Distinct().ToList(),
            Owner = caller.Id,
        };
        RoomOwnership.Join(room, caller.Id, now);
        foreach (var person in (cmd.People ?? []).Distinct()) RoomOwnership.Join(room, person, now);
        return (Results.Created($"/api/rooms/{room.Id}", new RoomCreated(room.Id)),
            RoomChange.Created(room).Noted(RoomEventKind.Created, caller.Id, null, now));
    }
}
