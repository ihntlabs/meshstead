using System.Security.Cryptography;
using Marten;
using Meshstead.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Meshstead.Identity;
using Meshstead.Orgs;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public sealed record PasswordSignIn(string? Name, string? Password);

public sealed record PasswordSignInChallengeResponse(bool TwoFactorRequired = true);

public static class PasswordSignInEndpoint
{
    /// <summary>An identifier longer than this is refused without a lookup; no sign-in name or email is near it.</summary>
    private const int MaxTypedName = Person.MaxEmailLength;

    /// <summary>A password longer than this is refused without hashing; none can be stored.</summary>
    private const int MaxTypedPassword = 128;

    /// <summary>A hash of a random password nobody knows, made once: what a sign-in verifies against when there is no real hash to.</summary>
    private static string? _dummyHash;

    /// <summary>A 403 while SSO-only mode is switched on, before anything else.</summary>
    public static Task<ProblemDetails> ValidateAsync(Marten.IQuerySession session, CancellationToken ct) =>
        LocalAuthGate.CheckAsync(session, orgId: null, ct);

    /// <summary>
    /// Signs in with a sign-in name and password: 204 with a persistent cookie, or the one titled 401 for every failure (a name
    /// nobody has, a wrong password, a locked login, a login with no password), so the answer says nothing about which. Every failure
    /// also does the same work, one hash verification, so its time says nothing either: a login that cannot be checked against its
    /// own hash is checked against a dummy one. <see cref="SignInManager{TUser}.CheckPasswordSignInAsync"/> is not used, because it
    /// skips the hash for a locked login. A wrong password counts toward the lockout. Nothing typed is logged. The route is anonymous
    /// and shares the password routes' per-address limit.
    /// </summary>
    // Idiom deviation: the 401 is decided by the check itself, which writes (the failed-attempt count), so it is an IResult (skill
    // wolverine-http-return-types, decision table, last row: a titled verdict only the write itself can reach).
    [AllowAnonymous]
    [EnableRateLimiting(PasswordRateLimit.Policy)]
    [WolverinePost("/api/auth/password/signin")]
    public static async Task<IResult> Post(PasswordSignIn cmd, UserManager<MeshsteadUser> users, IdentityDb db, SignInManager<MeshsteadUser> signIn,
        Marten.IQuerySession session, Marten.IDocumentStore store, HttpContext context, TimeProvider clock, CancellationToken ct)
    {
        // Length says nothing about an account, so these are refused without the hash.
        if (cmd.Name is not { Length: <= MaxTypedName } name || cmd.Password is not { Length: <= MaxTypedPassword } password)
            return Failed();

        MeshsteadUser? user = null;
        var trimmed = name.Trim();
        if (!trimmed.Contains('@', StringComparison.Ordinal))
        {
            user = await users.FindByNameAsync(SignInRules.Normalize(trimmed));
        }
        else if (Person.IsValidEmail(trimmed))
        {
            var matches = await session.Query<Person>()
                .Where(p => p.Email != null
                    && p.EmailVerifiedAt != null
                    && p.DisabledAt == null
                    && p.ErasedAt == null
                    && p.Email.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
                .Take(2)
                .ToListAsync(ct);
            if (matches.Count == 1)
                user = await users.FindByIdAsync(matches[0].Id.ToString());
        }

        if (user is null || user.PasswordHash is null || await users.IsLockedOutAsync(user))
        {
            users.PasswordHasher.VerifyHashedPassword(new MeshsteadUser(), DummyHash(users.PasswordHasher), password);
            return Failed();
        }

        if (!await users.CheckPasswordAsync(user, password))
        {
            // Counted atomically, so wrong guesses sent at once each count.
            await SignIns.CountFailureAsync(users, db, user);
            return Failed();
        }

        await SignIns.ResetFailuresAsync(db, user.Id);
        if (!await signIn.CanSignInAsync(user))
            return Failed();

        var batch = session.CreateBatchQuery();
        var personRead = batch.Load<Meshstead.Orgs.Person>(user.PersonId);
        var totpRead = batch.Load<UserTotp>(user.PersonId);
        await batch.Execute(ct);

        var person = await personRead;
        var totp = await totpRead;
        if (person is null || person.DisabledAt is not null || person.ErasedAt is not null)
            return Failed();

        if (totp is { Enabled: true })
        {
            var dataProtection = context.RequestServices.GetRequiredService<IDataProtectionProvider>();
            TwoFactorChallengeCookie.Issue(
                context,
                dataProtection,
                user.PersonId,
                user.SecurityStamp ?? "",
                clock.GetUtcNow(),
                isRecoveryReset: false);
            return Results.Ok(new PasswordSignInChallengeResponse());
        }

        if (context.Request.Cookies.ContainsKey(TwoFactorChallengeCookie.CookieName))
            TwoFactorChallengeCookie.Clear(context);

        await SignIns.SignInNewSessionAsync(context, store, signIn, user, person.OrgId, "pwd", clock, persistent: true, ct);
        return Results.NoContent();
    }

    private static IResult Failed() => Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: SignInRules.SignInFailedTitle);

    internal static string DummyHash(IPasswordHasher<MeshsteadUser> hasher) =>
        _dummyHash ??= hasher.HashPassword(new MeshsteadUser(), RandomNumberGenerator.GetHexString(32));
}
