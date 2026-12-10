using Marten;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Wolverine.Http;

namespace Meshstead.Web.Auth.Oidc;

public static class UnlinkOidcEndpoint
{
    public const string NotLinkedTitle = "No single sign-on account is linked.";
    public const string LastLoginMethodTitle = "Add a password or passkey before unlinking single sign-on.";

    public static async Task<(ExternalLoginLink? Link, OidcProviderConfig? Config, MeshsteadUser? Login, IList<UserPasskeyInfo> Passkeys)> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        UserManager<MeshsteadUser> users,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var linkTask = batch.Query<ExternalLoginLink>()
            .FirstOrDefault(l => l.OrgId == caller.OrgId && l.PersonId == caller.Id);
        var configTask = batch.Load<OidcProviderConfig>(caller.OrgId);
        await batch.Execute(ct);

        var login = await users.FindByIdAsync(caller.Id.ToString());
        var passkeys = login is null ? Array.Empty<UserPasskeyInfo>() : await users.GetPasskeysAsync(login);
        return (await linkTask, await configTask, login, passkeys);
    }

    public static ProblemDetails Validate(
        [NotBody] ExternalLoginLink? link,
        [NotBody] OidcProviderConfig? config,
        [NotBody] MeshsteadUser? login,
        [NotBody] IList<UserPasskeyInfo> passkeys,
        HttpContext httpContext,
        TimeProvider clock)
    {
        if (link is null)
            return new ProblemDetails { Status = StatusCodes.Status404NotFound, Title = NotLinkedTitle };

        if (!SignIns.SignedInRecently(httpContext, clock))
            return new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = SignInRules.NotRecentReverifyTitle };

        if (!SignInMethods.CanUnlinkOidc(login, passkeys.Count, link, config))
            return Refusals.Conflict(LastLoginMethodTitle);

        return WolverineContinue.NoProblems;
    }

    // Idiom deviation: cross-store ordering between EF Identity and Marten requires holding the EF row lock until the Marten ExternalLoginLink delete commits so concurrent credential removals cannot leave zero methods.
    [WolverineDelete("/api/me/oidc/link")]
    public static async Task<IResult> Delete(
        [NotBody] ExternalLoginLink? link,
        [NotBody] MeshsteadUser? login,
        UserManager<MeshsteadUser> users,
        IdentityDb db,
        IDocumentStore store,
        CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            var result = await users.UpdateAsync(login!);
            if (!result.Succeeded)
            {
                return SignIns.IsConcurrencyFailure(result)
                    ? Results.Problem(statusCode: StatusCodes.Status409Conflict, title: LastLoginMethodTitle)
                    : Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: "Could not unlink single sign-on.");
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: LastLoginMethodTitle);
        }

        await using (var s = store.LightweightSession())
        {
            s.Delete(link!);
            await s.SaveChangesAsync(ct);
        }

        await tx.CommitAsync(ct);
        return Results.NoContent();
    }
}
