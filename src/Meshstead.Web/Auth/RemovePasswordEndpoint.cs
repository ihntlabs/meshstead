using System.Security.Claims;
using Marten;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public static class RemovePasswordEndpoint
{
    public static async Task<(ProblemDetails, MeshsteadUser?)> LoadAsync(
        [NotBody] Person caller,
        UserManager<MeshsteadUser> users)
    {
        var login = await users.FindByIdAsync(caller.Id.ToString());
        if (login is null || login.PasswordHash is null)
            return (SignIns.Problem(StatusCodes.Status404NotFound, "No password is set on this account."), null);

        return (WolverineContinue.NoProblems, login);
    }

    public static async Task<ProblemDetails> ValidateAsync(
        [NotBody] Person caller,
        [NotBody] MeshsteadUser login,
        UserManager<MeshsteadUser> users,
        IQuerySession session,
        HttpContext context,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (!SignIns.SignedInRecently(context, clock))
            return SignIns.Problem(StatusCodes.Status403Forbidden, SignInRules.NotRecentReverifyTitle);

        var passkeyCount = (await users.GetPasskeysAsync(login)).Count;
        var config = await session.LoadAsync<OidcProviderConfig>(caller.OrgId, ct);
        var link = await Marten.QueryableExtensions.FirstOrDefaultAsync(
            session.Query<ExternalLoginLink>(), l => l.OrgId == caller.OrgId && l.PersonId == caller.Id, ct);

        if (!SignInMethods.CanRemovePassword(login, passkeyCount, link, config))
            return SignIns.Problem(StatusCodes.Status409Conflict, SignInRules.LastSignInMethodTitle);

        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Removes the caller's password and clears their chosen sign-in name back to the placeholder.
    /// Intentionally allowed even under <c>SsoOnly</c> so users can shed local password credentials.
    /// Deletes <see cref="UserTotp"/> in Marten before updating EF Identity so a failed step never
    /// strands a passwordless account with an orphaned active TOTP document.
    /// </summary>
    // Idiom deviation: deletes UserTotp before Identity's UpdateAsync write so cross-store failure never orphans TOTP.
    [EnableRateLimiting(PasswordRateLimit.Policy)]
    [WolverineDelete("/api/me/password")]
    public static async Task<(IResult, OutgoingMessages)> Delete(
        [NotBody] Person caller,
        [NotBody] MeshsteadUser login,
        UserManager<MeshsteadUser> users,
        IDocumentStore store,
        SignInManager<MeshsteadUser> signIn,
        ConnectionRegistry connections,
        HttpContext context,
        TimeProvider clock,
        CancellationToken ct)
    {
        // Step 1: Delete Marten UserTotp before EF Identity clears PasswordHash.
        await using (var s = store.LightweightSession())
        {
            s.Delete<UserTotp>(caller.Id);
            await s.SaveChangesAsync(ct);
        }

        // Step 2: Clear PasswordHash and rotate SecurityStamp in EF Identity.
        login.PasswordHash = null;
        login.UserName = login.PersonId.ToString("N");
        login.AccessFailedCount = 0;
        login.LockoutEnd = null;
        login.SecurityStamp = Guid.NewGuid().ToString("N");

        IdentityResult result;
        try
        {
            result = await users.UpdateAsync(login);
        }
        catch (DbUpdateConcurrencyException)
        {
            return (Results.Problem(statusCode: StatusCodes.Status409Conflict, title: SignInRules.ConcurrencyConflictTitle), []);
        }

        if (!result.Succeeded)
        {
            var err = SignIns.IsConcurrencyFailure(result)
                ? Results.Problem(statusCode: StatusCodes.Status409Conflict, title: SignInRules.ConcurrencyConflictTitle)
                : Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: "Could not remove the password.");
            return (err, []);
        }

        // Step 3: Downgrade "pwd+totp" -> "pwd" while preserving "passkey" / "oidc", and patch UserSession.SignInMethod.
        var currentAmr = context.User.FindFirstValue("amr");
        var nextAmr = currentAmr == SignIns.PasswordTotpAmr ? "pwd" : currentAmr;
        await SignIns.SignInAgainAfterCredentialChangeAsync(context, store, signIn, connections, login, caller.OrgId, clock,
            keepTime: true, overrideAmr: nextAmr, ct: ct);
        TwoFactorChallengeCookie.Clear(context);
        return (Results.NoContent(), [new NotifySecurityEvent(caller.OrgId, caller.Id, SecurityAlertKind.PasswordRemoved)]);
    }
}
