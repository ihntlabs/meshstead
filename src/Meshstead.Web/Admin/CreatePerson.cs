using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Meshstead.Web.Setup;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

/// <summary>The body of <c>POST /api/people</c>. <see cref="Role"/> is nullable so a body without one binds as none, not as the enum's zero (Admin).</summary>
public sealed record CreatePerson(string DisplayName, OrgRole? Role);

public sealed record PersonCreated(Guid PersonId, string InviteCode) : CreationResponse("/api/people/" + PersonId);

public sealed record OpenOrgRooms(IReadOnlyList<Room> Rooms);

public static class CreatePersonEndpoint
{
    public static async Task<OpenOrgRooms> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        new(await session.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.Kind == RoomKind.Shared && r.OpenToOrg && r.DeletingAt == null)
            .ToListAsync(ct));

    public static ProblemDetails Validate(CreatePerson cmd)
    {
        if (Names.Invalid(cmd.DisplayName))
            return new ProblemDetails { Status = 400, Title = "A display name is required (up to 100 characters)." };
        // The roles a person can be added with, named: anything else (no role given, or a number this build does not define, such as
        // the reserved 2) is unknown. A name that is not a role does not bind: Wolverine answers its 400 for an unreadable body.
        if (cmd.Role is not (OrgRole.Admin or OrgRole.Member))
            return new ProblemDetails { Status = 400, Title = "Unknown role." };
        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Adds a person to the caller's org (the caller middleware's <c>[NotBody] Person caller</c>) with their first invite, both inserted
    /// in the endpoint's one commit (<see cref="Storage.Insert{T}"/>), and joins them to any open-to-org shared rooms.
    /// 201 with the person's location, their id and the invite code.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/people")]
    public static (PersonCreated, Insert<Person>, Insert<Invite>, IEnumerable<IMartenOp>, OutgoingMessages) Post(
        CreatePerson cmd, [NotBody] Person caller, [NotBody] OpenOrgRooms openRooms, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var person = new Person
        {
            Id = Guid.NewGuid(),
            OrgId = caller.OrgId,
            DisplayName = cmd.DisplayName.Trim(),
            Role = cmd.Role!.Value, // Validate refused a missing role; .Value throws rather than default to Admin.
            CreatedAt = now,
        };
        var invite = Invite.Issue(person.Id, now);

        List<IMartenOp> ops = [];
        var cascade = new OutgoingMessages();
        foreach (var room in openRooms.Rooms)
        {
            List<Guid> before = [.. room.People];
            RoomOwnership.Join(room, person.Id, now);
            ops.Add(MartenOps.Update(room));
            ops.Add(MartenOps.Insert(new RoomAudit
            {
                Id = Guid.NewGuid(),
                RoomId = room.Id,
                OrgId = room.OrgId,
                Kind = RoomEventKind.PeopleChanged,
                Actor = caller.Id,
                Subject = person.Id,
                At = now,
            }));
            cascade.Add(LifecycleNotice.RoomChanged(room, before));
        }

        return (new PersonCreated(person.Id, invite.Id), Storage.Insert(person), Storage.Insert(invite), ops, cascade);
    }
}
