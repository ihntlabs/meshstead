using Marten;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Meshstead.Web.Preview;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Admin;

public sealed record AdminResetTotpTarget(Person? Person, UserTotp? Totp, MeshsteadUser? Login);

public static class AdminResetTotpEndpoint
{
    public static async Task<AdminResetTotpTarget> LoadAsync(
        Guid personId,
        [NotBody] Person caller,
        IQuerySession session,
        UserManager<MeshsteadUser> users,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var personRead = batch.Load<Person>(personId);
        var totpRead = batch.Load<UserTotp>(personId);
        await batch.Execute(ct);

        var person = await personRead;
        if (person is null || person.OrgId != caller.OrgId)
            return new AdminResetTotpTarget(null, null, null);

        var totp = await totpRead;
        var login = await users.FindByIdAsync(personId.ToString());
        return new AdminResetTotpTarget(person, totp, login);
    }

    public static ProblemDetails Validate([NotBody] AdminResetTotpTarget target, [NotBody] Person caller)
    {
        if (target.Person is null)
            return Refusals.NotFound();
        if (target.Person.Id == caller.Id)
            return Refusals.Conflict(SignInRules.AdminSelfResetTotpTitle);
        if (target.Person.ErasedAt is not null)
            return Refusals.Conflict(UpdatePersonRoleEndpoint.ErasedAccountTitle);
        if (target.Totp is not { Enabled: true })
            return Refusals.Conflict(SignInRules.AdminMemberTotpNotEnabledTitle);

        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Admin break-glass reset for another member's TOTP second factor (allowed on active and deactivated
    /// non-erased accounts). Rotates Identity <c>SecurityStamp</c> first and throws on unexpected EF store
    /// failure so Wolverine aborts before committing Marten ops (an old stamp never outlives a TOTP reset).
    /// </summary>
    // Idiom deviation: async Post because ASP.NET Identity UserManager<MeshsteadUser> runs against its own EF Core store
    // outside Marten's transaction; stamp rotation throws on failure to abort the Marten commit.
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/people/{personId}/reset-totp"), EmptyResponse]
    public static async Task<(IEnumerable<IMartenOp>, OutgoingMessages)> Post(
        Guid personId,
        [NotBody] AdminResetTotpTarget target,
        [NotBody] Person caller,
        UserManager<MeshsteadUser> users,
        IdentityDb db,
        PreviewSessionStore previews,
        ConnectionRegistry connections,
        HttpContext httpContext,
        TimeProvider clock)
    {
        var person = target.Person!;
        var now = clock.GetUtcNow();

        if (target.Login is { } login)
        {
            IdentityResult stampResult;
            try
            {
                stampResult = await users.UpdateSecurityStampAsync(login);
            }
            catch (DbUpdateConcurrencyException)
            {
                var reloaded = await users.FindByIdAsync(login.Id.ToString());
                if (reloaded is null)
                    throw new InvalidOperationException($"Login {login.Id} disappeared during admin TOTP reset.");
                stampResult = await users.UpdateSecurityStampAsync(reloaded);
            }

            if (!stampResult.Succeeded)
            {
                throw new InvalidOperationException(
                    $"Could not rotate Identity security stamp during admin TOTP reset for person {person.Id}.");
            }

            await SignIns.ResetFailuresAsync(db, login.Id);
        }

        previews.RevokeForPerson(person.Id);
        SignIns.CloseChatsOnceSent(httpContext, connections, person.Id);

        IEnumerable<IMartenOp> ops =
        [
            MartenOps.Delete<UserTotp>(person.Id),
            MartenOps.DeleteWhere<UserSession>(s => s.PersonId == person.Id),
            MartenOps.Insert(OrgAudit.Of(caller.OrgId, OrgAuditKind.PersonTotpReset, caller.Id, now, subject: person.Id)),
        ];
        OutgoingMessages cascade =
        [
            new NotifySecurityEvent(caller.OrgId, person.Id, SecurityAlertKind.TotpResetByAdmin),
        ];
        return (ops, cascade);
    }
}
