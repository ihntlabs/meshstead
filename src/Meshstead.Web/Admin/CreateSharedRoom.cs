using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Meshstead.Web.Setup;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record CreateSharedRoom(string Name, List<Guid>? People, List<string>? Agents);

/// <summary>
/// The 201 for a shared room created: its id, and (from <see cref="CreationResponse"/>) its location, which Wolverine also writes as
/// the <c>Location</c> header (skill wolverine-http-fundamentals, "Return type conventions"; owner's default 3: the body's <c>url</c> is
/// additive, and the web client reads only <c>roomId</c>).
/// </summary>
public sealed record SharedRoomCreated(Guid RoomId) : CreationResponse("/api/rooms/" + RoomId);

public static class CreateSharedRoomEndpoint
{
    /// <summary>The same refusal as a rename's: one rule for a room's name.</summary>
    public const string NameTitle = RenameRoomEndpoint.NameTitle;

    /// <summary>
    /// The guard: there is no room to gate, so it is the caller's role and the request. In this order: a 403 problem with the fixed RFC
    /// body (<see cref="Refusals.Forbidden"/>) for a guest, before anything is read; 400 for a blank or over-long name; 400 for a person
    /// or an agent that is not in the caller's org. The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static async Task<ProblemDetails> ValidateAsync(CreateSharedRoom cmd, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        if (caller.Role == OrgRole.Guest) return Refusals.Forbidden();
        if (Names.Invalid(cmd.Name)) return Refusals.BadRequest(NameTitle);

        var people = (cmd.People ?? []).Distinct().ToList();
        var agents = (cmd.Agents ?? []).Distinct().ToList();
        var problem = await RoomRules.CheckPeopleAsync(session, caller.OrgId, people, ct)
            ?? await RoomRules.CheckAgentsAsync(session, caller.OrgId, agents, ct);
        return problem is null ? WolverineContinue.NoProblems : Refusals.BadRequest(problem);
    }

    /// <summary>
    /// Any member or admin creates a shared room and owns it (a guest may not: <see cref="ValidateAsync"/>). The creator is
    /// joined first, whether or not they listed themselves, then everyone listed. Inserted with its <see cref="RoomEventKind.Created"/>
    /// audit in the endpoint's one commit. 201 with the new room's location and <see cref="SharedRoomCreated"/>.
    /// </summary>
    [WolverinePost("/api/rooms")]
    public static (SharedRoomCreated, RoomChange) Post(CreateSharedRoom cmd, [NotBody] Person caller, TimeProvider clock)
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
        return (new SharedRoomCreated(room.Id),
            RoomChange.Created(room).Noted(RoomEventKind.Created, caller.Id, null, now));
    }
}
