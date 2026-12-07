using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Meshstead.Identity;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public sealed record PasswordSignIn(string? Name, string? Password);

public static class PasswordSignInEndpoint
{
    /// <summary>A name longer than this is refused without a lookup; no sign-in name is near it.</summary>
    private const int MaxTypedName = 64;

    /// <summary>A password longer than this is refused without hashing; none can be stored.</summary>
    private const int MaxTypedPassword = 128;

    /// <summary>A hash of a random password nobody knows, made once: what a sign-in verifies against when there is no real hash to.</summary>
    private static string? _dummyHash;

    /// <summary>A 404 while passwords are switched off (<see cref="PasswordsAllowed"/>), before anything else.</summary>
    public static ProblemDetails Validate(HttpContext context) =>
        PasswordsAllowed.For(context) ? WolverineContinue.NoProblems : new ProblemDetails { Status = StatusCodes.Status404NotFound };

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
        Marten.IQuerySession session, TimeProvider clock, CancellationToken ct)
    {
        // Length says nothing about an account, so these are refused without the hash.
        if (cmd.Name is not { Length: <= MaxTypedName } name || cmd.Password is not { Length: <= MaxTypedPassword } password)
            return Failed();

        var user = await users.FindByNameAsync(SignInRules.Normalize(name));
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

        await users.ResetAccessFailedCountAsync(user);
        if (!await signIn.CanSignInAsync(user))
            return Failed();

        var person = await session.LoadAsync<Meshstead.Orgs.Person>(user.PersonId, ct);
        if (person?.DisabledAt is not null)
            return Failed();

        // As Identity's own password sign-in does: the cookie carries amr "pwd". And when this sign-in happened (SignIns).
        await signIn.SignInWithClaimsAsync(user, SignIns.PropertiesNow(clock), [new Claim("amr", "pwd")]);
        return Results.NoContent();
    }

    private static IResult Failed() => Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: SignInRules.SignInFailedTitle);

    internal static string DummyHash(IPasswordHasher<MeshsteadUser> hasher) =>
        _dummyHash ??= hasher.HashPassword(new MeshsteadUser(), RandomNumberGenerator.GetHexString(32));
}
