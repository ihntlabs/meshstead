using System.Security.Cryptography;
using System.Text.Json;
using JasperFx;
using Marten;
using Marten.Exceptions;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public sealed record CompletePasskeyReverify(JsonElement Credential);

public sealed record VerifyPassword(string Password, string? Code = null);

public static class BeginPasskeyReverifyEndpoint
{
    public static Task<ProblemDetails> BeforeAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct) =>
        LocalAuthGate.CheckAsync(session, caller.OrgId, ct);

    public static Task<(ProblemDetails, MeshsteadUser?)> LoadAsync(
        [NotBody] Person caller,
        UserManager<MeshsteadUser> users) =>
        SignIns.LoadLoginAsync(caller, users);

    public static async Task<ProblemDetails> ValidateAsync(
        [NotBody] MeshsteadUser login,
        UserManager<MeshsteadUser> users)
    {
        if ((await users.GetPasskeysAsync(login)).Count == 0)
            return SignIns.Problem(StatusCodes.Status400BadRequest, SignInRules.NoPasskeysTitle);

        return WolverineContinue.NoProblems;
    }

    // Idiom deviation: returns raw WebAuthn request options JSON built by ASP.NET Identity.
    [EnableRateLimiting(PasswordRateLimit.Policy)]
    [WolverinePost("/api/me/reverify/passkey/options")]
    public static async Task<ContentHttpResult> Post(
        [NotBody] Person caller,
        [NotBody] MeshsteadUser login,
        SignInManager<MeshsteadUser> signIn) =>
        TypedResults.Content(await signIn.MakePasskeyRequestOptionsAsync(login), "application/json");
}

public static class PasskeyReverifyEndpoint
{
    public static Task<ProblemDetails> BeforeAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct) =>
        LocalAuthGate.CheckAsync(session, caller.OrgId, ct);

    // Idiom deviation: performs WebAuthn assertion and updates passkey sign count before refreshing the cookie.
    [EnableRateLimiting(PasswordRateLimit.Policy)]
    [WolverinePost("/api/me/reverify/passkey")]
    public static async Task<IResult> Post(
        CompletePasskeyReverify cmd,
        [NotBody] Person caller,
        SignInManager<MeshsteadUser> signIn,
        HttpContext context,
        TimeProvider clock)
    {
        PasskeyAssertionResult<MeshsteadUser> assertion;
        try
        {
            assertion = await signIn.PerformPasskeyAssertionAsync(cmd.Credential.GetRawText());
        }
        catch (Exception e) when (e is PasskeyException or JsonException or InvalidOperationException or FormatException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: PasskeyRegisterEndpoint.UnverifiedTitle,
                detail: e.Message);
        }

        if (!assertion.Succeeded)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: PasskeyRegisterEndpoint.UnverifiedTitle,
                detail: assertion.Failure?.Message);
        }

        if (assertion.User.PersonId != caller.Id)
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: SignInRules.PasskeyWrongAccountTitle);

        IdentityResult stored;
        try
        {
            stored = await signIn.UserManager.AddOrUpdatePasskeyAsync(assertion.User, assertion.Passkey);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: SignInRules.ConcurrencyConflictTitle);
        }

        if (!stored.Succeeded)
        {
            return SignIns.IsConcurrencyFailure(stored)
                ? Results.Problem(statusCode: StatusCodes.Status409Conflict, title: SignInRules.ConcurrencyConflictTitle)
                : Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: "Could not store the passkey.");
        }

        await SignIns.RefreshRecentSignInAsync(context, signIn, assertion.User, clock, fallbackAmr: "passkey");
        return Results.NoContent();
    }
}

public static class PasswordReverifyEndpoint
{
    public static Task<ProblemDetails> BeforeAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct) =>
        LocalAuthGate.CheckAsync(session, caller.OrgId, ct);

    public static Task<(ProblemDetails, MeshsteadUser?)> LoadAsync(
        [NotBody] Person caller,
        UserManager<MeshsteadUser> users) =>
        SignIns.LoadLoginAsync(caller, users);

    // Idiom deviation: IsCurrentPasswordAsync writes failed-attempt counts on mismatch, and TOTP step-up updates UserTotp under optimistic concurrency.
    [EnableRateLimiting(PasswordRateLimit.Policy)]
    [WolverinePost("/api/me/reverify/password")]
    public static async Task<IResult> Post(
        VerifyPassword cmd,
        [NotBody] Person caller,
        [NotBody] MeshsteadUser login,
        UserManager<MeshsteadUser> users,
        IdentityDb db,
        IDocumentStore store,
        ITotpSecretProtector protector,
        SignInManager<MeshsteadUser> signIn,
        HttpContext context,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (!await SignIns.IsCurrentPasswordAsync(users, db, login, cmd.Password))
            return SignIns.Refused(StatusCodes.Status400BadRequest, SignInRules.WrongCurrentTitle);

        await using var w = store.LightweightSession();
        var totp = await w.LoadAsync<UserTotp>(caller.Id, ct);
        if (totp is not { Enabled: true })
        {
            await SignIns.RefreshRecentSignInAsync(context, signIn, login, clock, fallbackAmr: "pwd");
            return Results.NoContent();
        }

        var now = clock.GetUtcNow();
        var candidate = cmd.Code is { Length: <= 64 } raw ? raw : null;
        var matched = false;
        var replayed = false;
        var usedRecoveryCode = false;
        long? matchedStep = null;
        var matchedRecoveryIndex = -1;

        if (candidate is not null && TotpAuthenticator.TryNormalizeCode(candidate, out _))
        {
            if (totp.ProtectedSecret is { Length: > 0 } protectedSecret
                && protector.TryUnprotect(caller.Id, protectedSecret, out var secretBytes))
            {
                try
                {
                    if (secretBytes.Length == TotpAuthenticator.SecretByteLength)
                    {
                        var outcome = TotpAuthenticator.Verify(secretBytes, candidate, now, totp.LastUsedTimeStep);
                        replayed = outcome.IsReplayed;
                        if (outcome.IsMatch && outcome.MatchedStep is { } step)
                        {
                            matched = true;
                            matchedStep = step;
                        }
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(secretBytes);
                }
            }
        }
        else if (candidate is not null && TotpRecoveryCodes.IsRecoveryCodeShape(candidate))
        {
            if (TotpRecoveryCodes.TryMatch(totp.RecoveryCodes, candidate, out matchedRecoveryIndex))
            {
                matched = true;
                usedRecoveryCode = true;
            }
        }

        if (replayed)
            return SignIns.Refused(StatusCodes.Status400BadRequest, SignInRules.TotpCodeJustUsedTitle);

        if (!matched)
        {
            await SignIns.CountFailureAsync(users, db, login);
            return SignIns.Refused(StatusCodes.Status400BadRequest, SignInRules.InvalidTotpOrRecoveryCodeTitle);
        }

        if (usedRecoveryCode)
            totp.RecoveryCodes.RemoveAt(matchedRecoveryIndex);
        else if (matchedStep is { } step)
            totp.LastUsedTimeStep = step;
        totp.LastVerifiedAt = now;
        w.Update(totp);

        try
        {
            await w.SaveChangesAsync(ct);
        }
        catch (NonExistentDocumentException)
        {
            return SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.ConcurrencyConflictTitle);
        }
        catch (ConcurrencyException)
        {
            if (!usedRecoveryCode || candidate is null)
                return SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.ConcurrencyConflictTitle);

            await using var w2 = store.LightweightSession();
            var retryTotp = await w2.LoadAsync<UserTotp>(caller.Id, ct);
            if (retryTotp is not { Enabled: true }
                || !TotpRecoveryCodes.TryMatch(retryTotp.RecoveryCodes, candidate, out var retryIdx))
            {
                return SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.ConcurrencyConflictTitle);
            }

            retryTotp.RecoveryCodes.RemoveAt(retryIdx);
            retryTotp.LastVerifiedAt = now;
            w2.Update(retryTotp);
            try
            {
                await w2.SaveChangesAsync(ct);
            }
            catch (Exception e) when (e is NonExistentDocumentException or ConcurrencyException)
            {
                return SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.ConcurrencyConflictTitle);
            }
        }

        await SignIns.ResetFailuresAsync(db, login.Id);
        await SignIns.RefreshRecentSignInAsync(context, signIn, login, clock, fallbackAmr: SignIns.PasswordTotpAmr);
        return Results.NoContent();
    }
}
