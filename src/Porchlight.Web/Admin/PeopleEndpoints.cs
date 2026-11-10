using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Porchlight.Circles;
using Porchlight.Web.Auth;
using Porchlight.Web.Setup;
using Wolverine.Http;

namespace Porchlight.Web.Admin;

public sealed record CreatePerson(string DisplayName, CircleRole Role);

public sealed record PersonCreated(Guid PersonId, string InviteCode) : CreationResponse("/api/people/" + PersonId);

public sealed record InviteIssued(Guid PersonId, string InviteCode);

public sealed record PersonSummary(Guid Id, string DisplayName, CircleRole Role);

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
            CircleId = caller.CircleId,
            DisplayName = cmd.DisplayName.Trim(),
            Role = cmd.Role,
        };
        var invite = Invite.Issue(person.Id, clock.GetUtcNow());
        session.Insert(person);
        session.Insert(invite);
        return new PersonCreated(person.Id, invite.Id);
    }
}

public static class ReissueInviteEndpoint
{
    /// <summary>Issues a fresh invite and withdraws any unused ones, so a lost link stops working.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/people/{id}/invite")]
    public static async Task<InviteIssued?> Post(Guid id, ClaimsPrincipal user, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var person = await session.LoadAsync<Person>(id, ct);
        if (person is null || person.CircleId != caller.CircleId) return null;

        session.DeleteWhere<Invite>(i => i.PersonId == id && i.UsedAt == null);
        var invite = Invite.Issue(id, clock.GetUtcNow());
        session.Insert(invite);
        return new InviteIssued(id, invite.Id);
    }
}

public static class ListPeopleEndpoint
{
    [WolverineGet("/api/people")]
    public static async Task<IReadOnlyList<PersonSummary>> Get(ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var people = await session.Query<Person>()
            .Where(p => p.CircleId == caller.CircleId)
            .OrderBy(p => p.DisplayName)
            .ToListAsync(ct);
        return people.Select(p => new PersonSummary(p.Id, p.DisplayName, p.Role)).ToList();
    }
}
