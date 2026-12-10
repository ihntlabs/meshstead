using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record UpdatePersonEmail(string? Email);

public sealed record PersonEmailTarget(Person? Person);

public static class UpdatePersonEmailEndpoint
{
    public static async Task<PersonEmailTarget> LoadAsync(Guid id, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var target = await session.LoadAsync<Person>(id, ct);
        return new PersonEmailTarget(target is not null && target.OrgId == caller.OrgId ? target : null);
    }

    public static ProblemDetails Validate(UpdatePersonEmail? cmd, [NotBody] PersonEmailTarget target)
    {
        if (target.Person is null)
            return Refusals.NotFound();

        if (!string.IsNullOrWhiteSpace(cmd?.Email) && !Person.IsValidEmail(cmd.Email))
            return Refusals.BadRequest("Please enter a valid email address.");

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/people/{id}/email"), EmptyResponse]
    public static (IStorageAction<Person>, OutgoingMessages) Put(
        Guid id,
        UpdatePersonEmail? cmd,
        [NotBody] Person caller,
        [NotBody] PersonEmailTarget target)
    {
        var person = target.Person!;
        var previousEmail = person.Email;
        var nextEmail = string.IsNullOrWhiteSpace(cmd?.Email) ? null : cmd.Email.Trim();
        person.Email = nextEmail;

        var outgoing = new OutgoingMessages();
        if (!string.Equals(previousEmail, nextEmail, StringComparison.OrdinalIgnoreCase))
            outgoing.Add(new NotifySecurityEvent(caller.OrgId, person.Id, SecurityAlertKind.EmailChanged, previousEmail));

        return (Storage.Store(person), outgoing);
    }
}
