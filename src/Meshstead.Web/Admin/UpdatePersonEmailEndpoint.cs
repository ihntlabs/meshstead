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

public sealed record PersonEmailTarget(Person? Person, bool EmailTaken);

public static class UpdatePersonEmailEndpoint
{
    public static async Task<PersonEmailTarget> LoadAsync(Guid id, UpdatePersonEmail? cmd, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var nextEmail = string.IsNullOrWhiteSpace(cmd?.Email) ? null : cmd.Email.Trim();
        var batch = session.CreateBatchQuery();
        var targetTask = batch.Load<Person>(id);
        var takenTask = nextEmail is not null
            ? batch.Query<Person>().Any(p => p.OrgId == caller.OrgId && p.Id != id && p.Email != null && p.Email.Equals(nextEmail, StringComparison.OrdinalIgnoreCase))
            : null;
        await batch.Execute(ct);
        var target = await targetTask;
        return new PersonEmailTarget(target is not null && target.OrgId == caller.OrgId ? target : null, takenTask is not null && await takenTask);
    }

    public static ProblemDetails Validate(UpdatePersonEmail? cmd, [NotBody] PersonEmailTarget target)
    {
        if (target.Person is null)
            return Refusals.NotFound();

        if (target.Person.ErasedAt is not null)
            return Refusals.Conflict(UpdatePersonRoleEndpoint.ErasedAccountTitle);

        if (!string.IsNullOrWhiteSpace(cmd?.Email) && !Person.IsValidEmail(cmd.Email))
            return Refusals.BadRequest("Please enter a valid email address.");

        if (target.EmailTaken)
            return Refusals.Conflict("That email address is already in use by another member.");

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/people/{id}/email"), EmptyResponse]
    public static (IEnumerable<IMartenOp>, OutgoingMessages) Put(
        Guid id,
        UpdatePersonEmail? cmd,
        [NotBody] Person caller,
        [NotBody] PersonEmailTarget target)
    {
        var person = target.Person!;
        var previousEmail = person.Email;
        var nextEmail = string.IsNullOrWhiteSpace(cmd?.Email) ? null : cmd.Email.Trim();

        if (string.Equals(previousEmail, nextEmail, StringComparison.OrdinalIgnoreCase))
            return ([], []);

        person.Email = nextEmail;
        person.EmailVerifiedAt = null;
        person.PendingEmail = null;

        IMartenOp[] ops =
        [
            MartenOps.Store(person),
            MartenOps.DeleteWhere<EmailVerificationToken>(t => t.PersonId == person.Id && t.UsedAt == null),
        ];

        OutgoingMessages outgoing = [new NotifySecurityEvent(caller.OrgId, person.Id, SecurityAlertKind.EmailChanged, previousEmail)];
        return (ops, outgoing);
    }
}
