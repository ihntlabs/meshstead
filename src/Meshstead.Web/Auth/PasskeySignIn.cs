using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Identity;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public sealed record CompletePasskeySignIn(JsonElement Credential);

public static class PasskeySignInEndpoint
{
    public static Task<ProblemDetails> ValidateAsync(Marten.IQuerySession session, CancellationToken ct) =>
        LocalAuthGate.CheckAsync(session, orgId: null, ct);

    /// <summary>
    /// The sign-in ceremony: 204 with the sign-in cookie for a credential Identity accepts, an empty 401 for any other (a rejected
    /// credential, or one that does not parse). The status is chosen by the ceremony itself, which is the act, so it is the method's
    /// <c>int</c> (skill wolverine-http-return-types, decision table: a status chosen after the write, with no body). The route is
    /// anonymous: the credential, not a caller, says who is signing in.
    /// </summary>
    /// <remarks>
    /// It does what <see cref="SignInManager{TUser}.PasskeySignInAsync"/> does, step by step, except refuse a locked-out login: the
    /// lockout guards the password, and five wrong guesses by a stranger must not shut the person out of their passkey. So: the
    /// assertion, then <see cref="SignInManager{TUser}.CanSignInAsync"/>, then the passkey stored again (its new sign count and
    /// authenticator data; a failed store refuses), then the cookie, non-persistent and with amr "pwd", as Identity issues it, and with
    /// the sign-in time (<see cref="SignIns.PropertiesNow"/>).
    /// </remarks>
    [AllowAnonymous]
    [WolverinePost("/api/auth/passkey/signin")]
    public static async Task<int> Post(CompletePasskeySignIn cmd, SignInManager<MeshsteadUser> signIn, Marten.IQuerySession session, Marten.IDocumentStore store, HttpContext context, ILogger<CompletePasskeySignIn> logger, TimeProvider clock, CancellationToken ct)
    {
        try
        {
            var assertion = await signIn.PerformPasskeyAssertionAsync(cmd.Credential.GetRawText());
            if (!assertion.Succeeded || !await signIn.CanSignInAsync(assertion.User))
                return StatusCodes.Status401Unauthorized;

            var person = await session.LoadAsync<Meshstead.Orgs.Person>(assertion.User.PersonId, ct);
            if (person is { DisabledAt: not null } or { ErasedAt: not null })
                return StatusCodes.Status401Unauthorized;

            var stored = await signIn.UserManager.AddOrUpdatePasskeyAsync(assertion.User, assertion.Passkey);
            if (!stored.Succeeded)
                return StatusCodes.Status401Unauthorized;

            await SignIns.SignInNewSessionAsync(context, store, signIn, assertion.User, person?.OrgId ?? Guid.Empty, "passkey", clock, persistent: false, ct);
            return StatusCodes.Status204NoContent;
        }
        catch (Exception e) when (e is PasskeyException or JsonException or InvalidOperationException or FormatException)
        {
            logger.LogInformation(e, "Passkey sign-in rejected.");
            return StatusCodes.Status401Unauthorized;
        }
    }
}
