using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Meshstead.Web.Setup;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record CreateSharedRoom(string Name, List<Guid>? People, List<string>? Agents, bool OpenToOrg = false,
    Guid? GroupId = null, bool OpenToGroup = false);

public sealed record OrgMembersForRoom(IReadOnlyList<Guid> Ids);

public sealed record RoomGroupContext(OrgGroup? Group);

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

    public static async Task<(OrgMembersForRoom, RoomGroupContext)> LoadAsync(
        CreateSharedRoom cmd, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var orgMembers = cmd.OpenToOrg
            ? new OrgMembersForRoom(await RoomRules.OrgPersonIdsAsync(session, caller.OrgId, ct))
            : new OrgMembersForRoom([]);
        var group = cmd.GroupId is { } gid
            ? await session.LoadAsync<OrgGroup>(gid, ct)
            : null;
        return (orgMembers, new RoomGroupContext(group));
    }

    /// <summary>
    /// The guard: there is no room to gate, so it is the request. In this order: 400 for a blank or over-long name;
    /// 400 for conflicting org/group flags or missing group; 400 for a person or an agent that is not in the caller's org;
    /// 403 for a group-restricted agent the caller cannot access.
    /// </summary>
    public static async Task<ProblemDetails> ValidateAsync(
        CreateSharedRoom cmd, [NotBody] Person caller, IQuerySession session, CancellationToken ct, [NotBody] RoomGroupContext? groupContext = null)
    {
        if (Names.Invalid(cmd.Name)) return Refusals.BadRequest(NameTitle);
        if (cmd.OpenToOrg && cmd.GroupId is not null)
            return Refusals.BadRequest("A room cannot be open to the entire organization and scoped to a group at the same time.");
        if (cmd.OpenToGroup && cmd.GroupId is null)
            return Refusals.BadRequest("A group must be selected when opening a room to a group.");
        if (cmd.GroupId is { } gid)
        {
            var group = groupContext?.Group ?? await session.LoadAsync<OrgGroup>(gid, ct);
            if (group is null || group.OrgId != caller.OrgId)
                return Refusals.BadRequest("The selected group does not exist in this organization.");
        }

        var people = (cmd.OpenToOrg || cmd.OpenToGroup) ? [] : (cmd.People ?? []).Distinct().ToList();
        var agents = (cmd.Agents ?? []).Distinct().ToList();
        if (await RoomRules.CheckPeopleAsync(session, caller.OrgId, people, ct) is { } peopleProblem)
            return Refusals.BadRequest(peopleProblem);
        if (await RoomRules.CheckAgentsForCallerAsync(session, caller, agents, ct) is { } agentProblem)
            return new ProblemDetails { Status = agentProblem.Status, Title = agentProblem.Title };
        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Any person of the org creates a shared room and owns it. The creator is joined first, whether or not they listed themselves,
    /// then everyone listed (or everyone in the org when <see cref="CreateSharedRoom.OpenToOrg"/> is true, or everyone in the group
    /// when <see cref="CreateSharedRoom.OpenToGroup"/> is true). Inserted with its
    /// <see cref="RoomEventKind.Created"/> audit in the endpoint's one commit. 201 with the new room's location and <see cref="SharedRoomCreated"/>.
    /// </summary>
    [WolverinePost("/api/rooms")]
    public static (SharedRoomCreated, RoomChange) Post(CreateSharedRoom cmd, [NotBody] Person caller, TimeProvider clock,
        [NotBody] OrgMembersForRoom? orgMembers = null, [NotBody] RoomGroupContext? groupContext = null)
    {
        var now = clock.GetUtcNow();
        var openToGroup = cmd.GroupId is not null && cmd.OpenToGroup;
        var room = new Room
        {
            Id = Guid.NewGuid(),
            OrgId = caller.OrgId,
            Kind = RoomKind.Shared,
            Name = cmd.Name.Trim(),
            Agents = (cmd.Agents ?? []).Distinct().ToList(),
            Owner = caller.Id,
            OpenToOrg = cmd.OpenToOrg,
            GroupId = cmd.GroupId,
            OpenToGroup = openToGroup,
        };
        RoomOwnership.Join(room, caller.Id, now);
        IReadOnlyList<Guid> initialPeople = cmd.OpenToOrg
            ? (orgMembers?.Ids ?? [])
            : openToGroup && groupContext?.Group is not null
                ? groupContext.Group.Members
                : (IReadOnlyList<Guid>)(cmd.People ?? []);
        foreach (var person in initialPeople.Distinct()) RoomOwnership.Join(room, person, now);
        return (new SharedRoomCreated(room.Id),
            RoomChange.Created(room).Noted(RoomEventKind.Created, caller.Id, null, now));
    }
}
