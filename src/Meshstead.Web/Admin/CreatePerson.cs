using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Core.SystemMail;
using Meshstead.Messages;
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
public sealed record CreatePerson(string DisplayName, OrgRole? Role, string? Email = null);

public sealed record PersonCreated(Guid PersonId, string InviteCode, bool EmailSent = false) : CreationResponse("/api/people/" + PersonId);

public sealed record OpenOrgRooms(IReadOnlyList<Room> Rooms, SystemEmailSetting? SystemEmail, Organization? Org, bool EmailTaken);

public static class CreatePersonEndpoint
{
    public static async Task<OpenOrgRooms> LoadAsync(CreatePerson? cmd, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var email = string.IsNullOrWhiteSpace(cmd?.Email) ? null : cmd.Email.Trim();
        var batch = session.CreateBatchQuery();
        var roomsTask = batch.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.Kind == RoomKind.Shared && r.OpenToOrg && r.DeletingAt == null)
            .ToList();
        var emailTask = batch.Load<SystemEmailSetting>(caller.OrgId);
        var orgTask = batch.Load<Organization>(caller.OrgId);
        var takenTask = email is not null
            ? batch.Query<Person>().Any(p => p.OrgId == caller.OrgId && p.Email != null && p.Email.Equals(email, StringComparison.OrdinalIgnoreCase))
            : null;
        await batch.Execute(ct);
        return new(await roomsTask, await emailTask, await orgTask, takenTask is not null && await takenTask);
    }

    public static ProblemDetails Validate(CreatePerson cmd, [NotBody] OpenOrgRooms openRooms)
    {
        if (Names.Invalid(cmd.DisplayName))
            return new ProblemDetails { Status = 400, Title = "A display name is required (up to 100 characters)." };
        // The roles a person can be added with, named: anything else (no role given, or a number this build does not define, such as
        // the reserved 2) is unknown. A name that is not a role does not bind: Wolverine answers its 400 for an unreadable body.
        if (cmd.Role is not (OrgRole.Admin or OrgRole.Member))
            return new ProblemDetails { Status = 400, Title = "Unknown role." };
        if (!string.IsNullOrWhiteSpace(cmd.Email) && !Person.IsValidEmail(cmd.Email))
            return Refusals.BadRequest("Please enter a valid email address.");
        if (openRooms.EmailTaken)
            return Refusals.Conflict("That email address is already in use by another member.");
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
        CreatePerson cmd, [NotBody] Person caller, [NotBody] OpenOrgRooms openRooms, PublicUrl publicUrl, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var email = string.IsNullOrWhiteSpace(cmd.Email) ? null : cmd.Email.Trim();
        var person = new Person
        {
            Id = Guid.NewGuid(),
            OrgId = caller.OrgId,
            DisplayName = cmd.DisplayName.Trim(),
            Role = cmd.Role!.Value, // Validate refused a missing role; .Value throws rather than default to Admin.
            Email = email,
            CreatedAt = now,
        };
        var emailSent = email is not null && openRooms.SystemEmail is { Enabled: true };
        var (invite, inviteCode) = Invite.Issue(person.Id, now, sentToEmail: emailSent ? email : null);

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

        if (emailSent)
        {
            var orgName = openRooms.Org?.Name ?? "Meshstead";
            var link = $"{publicUrl.Value.ToString().TrimEnd('/')}/register?code={Uri.EscapeDataString(inviteCode)}";
            cascade.Add(new SendSystemEmail(
                caller.OrgId,
                email!,
                $"You're invited to {orgName} on Meshstead",
                $"{caller.DisplayName} invited you to join {orgName} on Meshstead.\n\nAccept your invite here:\n{link}\n\nThis link expires in 72 hours.",
                "invite"));
        }

        return (new PersonCreated(person.Id, inviteCode, emailSent), Storage.Insert(person), Storage.Insert(invite), ops, cascade);
    }
}
