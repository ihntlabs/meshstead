using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.Web.Setup;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

/// <summary>The body of <c>POST /api/people</c>. <see cref="Role"/> is nullable so a body without one binds as none, not as the enum's zero (Admin).</summary>
public sealed record CreatePerson(string DisplayName, OrgRole? Role);

public sealed record PersonCreated(Guid PersonId, string InviteCode) : CreationResponse("/api/people/" + PersonId);

public static class CreatePersonEndpoint
{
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
    /// in the endpoint's one commit (<see cref="Storage.Insert{T}"/>). 201 with the person's location, their id and the invite code.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/people")]
    public static (PersonCreated, Insert<Person>, Insert<Invite>) Post(CreatePerson cmd, [NotBody] Person caller, TimeProvider clock)
    {
        var person = new Person
        {
            Id = Guid.NewGuid(),
            OrgId = caller.OrgId,
            DisplayName = cmd.DisplayName.Trim(),
            Role = cmd.Role!.Value, // Validate refused a missing role; .Value throws rather than default to Admin.
            CreatedAt = clock.GetUtcNow(),
        };
        var invite = Invite.Issue(person.Id, clock.GetUtcNow());
        return (new PersonCreated(person.Id, invite.Id), Storage.Insert(person), Storage.Insert(invite));
    }
}
