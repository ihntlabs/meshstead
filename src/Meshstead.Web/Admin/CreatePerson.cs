using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.Web.Setup;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record CreatePerson(string DisplayName, OrgRole Role);

public sealed record PersonCreated(Guid PersonId, string InviteCode) : CreationResponse("/api/people/" + PersonId);

public static class CreatePersonEndpoint
{
    public static ProblemDetails Validate(CreatePerson cmd)
    {
        if (Names.Invalid(cmd.DisplayName))
            return new ProblemDetails { Status = 400, Title = "A display name is required (up to 100 characters)." };
        if (!Enum.IsDefined(cmd.Role))
            return new ProblemDetails { Status = 400, Title = "Unknown role." };
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/people")]
    public static async Task<PersonCreated> Post(CreatePerson cmd, ClaimsPrincipal user, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var person = new Person
        {
            Id = Guid.NewGuid(),
            OrgId = caller.OrgId,
            DisplayName = cmd.DisplayName.Trim(),
            Role = cmd.Role,
            CreatedAt = clock.GetUtcNow(),
        };
        var invite = Invite.Issue(person.Id, clock.GetUtcNow());
        session.Insert(person);
        session.Insert(invite);
        return new PersonCreated(person.Id, invite.Id);
    }
}
