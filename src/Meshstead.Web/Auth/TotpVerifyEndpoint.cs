using System.Security.Cryptography;
using JasperFx;
using Marten;
using Marten.Exceptions;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public sealed record VerifyTotpSignIn(string? Code);

public sealed record TotpSignInVerified(bool UsedRecoveryCode, int? RemainingRecoveryCodes = null);

public static class TotpVerifyEndpoint
{
    private const int MaxCodeLength = 64;

    /// <summary>
    /// Completes a password sign-in (or recovery-link password reset) challenged with <c>meshstead.2fa</c>.
    /// Validates the 6-digit TOTP code against <see cref="UserTotp.LastUsedTimeStep"/> or consumes a single-use
    /// recovery code under Marten optimistic concurrency, records the challenge nonce in
    /// <see cref="UserTotp.ConsumedChallenges"/>, clears the challenge cookie, and issues <c>meshstead.auth</c>
    /// carrying <c>amr = "pwd+totp"</c>.
    /// </summary>
    // Idiom deviation: returns IResult because the 401/403 verdict depends on cookie decryption,
    // optimistic-concurrency commit on UserTotp, and raw-SQL lockout updates inside the same handler.
    [AllowAnonymous]
    [EnableRateLimiting(PasswordRateLimit.Policy)]
    [WolverinePost("/api/auth/totp/verify")]
    public static async Task<IResult> Post(
        VerifyTotpSignIn cmd,
        UserManager<MeshsteadUser> users,
        IdentityDb db,
        SignInManager<MeshsteadUser> signIn,
        IQuerySession session,
        IDocumentStore store,
        ITotpSecretProtector protector,
        IDataProtectionProvider dataProtection,
        HttpContext context,
        TimeProvider clock,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var hasChallenge = TwoFactorChallengeCookie.TryRead(context, dataProtection, now, out var payload);

        if (!hasChallenge || payload is null)
        {
            var gate = await LocalAuthGate.CheckAsync(session, orgId: null, ct);
            if (!ReferenceEquals(gate, WolverineContinue.NoProblems))
                return Results.Problem(gate);

            TwoFactorChallengeCookie.Clear(context);
            return Failed();
        }

        if (!payload.IsRecoveryReset)
        {
            var gate = await LocalAuthGate.CheckAsync(session, orgId: null, ct);
            if (!ReferenceEquals(gate, WolverineContinue.NoProblems))
            {
                TwoFactorChallengeCookie.Clear(context);
                return Results.Problem(gate);
            }
        }

        var user = await users.FindByIdAsync(payload.PersonId.ToString());
        var person = await session.LoadAsync<Person>(payload.PersonId, ct);
        if (user is null
            || user.PasswordHash is null
            || person is not { IsActive: true }
            || !await signIn.CanSignInAsync(user)
            || !TwoFactorChallengeCookie.SecurityStampMatches(user.SecurityStamp, payload.SecurityStamp)
            || await SignIns.IsLockedOutNowAsync(db, user.Id))
        {
            TwoFactorChallengeCookie.Clear(context);
            return Failed();
        }

        await using var w = store.LightweightSession();
        var currentTotp = await w.LoadAsync<UserTotp>(user.PersonId, ct);
        if (currentTotp is null
            || !currentTotp.Enabled
            || currentTotp.ConsumedChallenges.Any(c => c.ChallengeId == payload.ChallengeId))
        {
            TwoFactorChallengeCookie.Clear(context);
            return Failed();
        }

        var candidate = cmd.Code is { Length: <= MaxCodeLength } raw ? raw : null;
        var matched = false;
        var usedRecoveryCode = false;
        long? matchedStep = null;
        int matchedRecoveryIndex = -1;

        if (candidate is not null && TotpAuthenticator.TryNormalizeCode(candidate, out _))
        {
            if (currentTotp.ProtectedSecret is { Length: > 0 } protectedSecret
                && protector.TryUnprotect(user.PersonId, protectedSecret, out var secretBytes))
            {
                try
                {
                    if (secretBytes.Length == TotpAuthenticator.SecretByteLength)
                    {
                        var outcome = TotpAuthenticator.Verify(secretBytes, candidate, now, currentTotp.LastUsedTimeStep);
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
            if (TotpRecoveryCodes.TryMatch(currentTotp.RecoveryCodes, candidate, out matchedRecoveryIndex))
            {
                matched = true;
                usedRecoveryCode = true;
            }
        }

        if (!matched)
        {
            await SignIns.CountFailureAsync(users, db, user);
            if (await SignIns.IsLockedOutNowAsync(db, user.Id))
                TwoFactorChallengeCookie.Clear(context);
            return Failed();
        }

        int? remainingRecoveryCodes = null;
        ApplyConsumption(currentTotp, usedRecoveryCode, matchedStep, matchedRecoveryIndex, payload, now);
        remainingRecoveryCodes = usedRecoveryCode ? currentTotp.RecoveryCodes.Count : null;
        w.Update(currentTotp);

        try
        {
            await w.SaveChangesAsync(ct);
        }
        catch (NonExistentDocumentException)
        {
            TwoFactorChallengeCookie.Clear(context);
            return Failed();
        }
        catch (ConcurrencyException)
        {
            if (!usedRecoveryCode || candidate is null)
                return Failed();

            var retried = await RetryRecoveryCodeAsync(store, user.PersonId, candidate, payload, now, ct);
            if (retried is null)
                return Failed();

            remainingRecoveryCodes = retried.Value;
        }

        await SignIns.ResetFailuresAsync(db, user.Id);
        TwoFactorChallengeCookie.Clear(context);
        await SignIns.SignInNewSessionAsync(context, store, signIn, user, person.OrgId, SignIns.PasswordTotpAmr, clock, persistent: true, ct);
        return Results.Ok(new TotpSignInVerified(usedRecoveryCode, remainingRecoveryCodes));
    }

    private static async Task<int?> RetryRecoveryCodeAsync(
        IDocumentStore store,
        Guid personId,
        string candidate,
        TwoFactorChallengePayload payload,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await using var w2 = store.LightweightSession();
        var retryTotp = await w2.LoadAsync<UserTotp>(personId, ct);
        if (retryTotp is not { Enabled: true }
            || retryTotp.ConsumedChallenges.Any(c => c.ChallengeId == payload.ChallengeId)
            || !TotpRecoveryCodes.TryMatch(retryTotp.RecoveryCodes, candidate, out var retryIdx))
        {
            return null;
        }

        ApplyConsumption(retryTotp, usedRecoveryCode: true, matchedStep: null, retryIdx, payload, now);
        w2.Update(retryTotp);
        try
        {
            await w2.SaveChangesAsync(ct);
            return retryTotp.RecoveryCodes.Count;
        }
        catch (NonExistentDocumentException)
        {
            return null;
        }
        catch (ConcurrencyException)
        {
            return null;
        }
    }

    private static void ApplyConsumption(
        UserTotp totp,
        bool usedRecoveryCode,
        long? matchedStep,
        int matchedRecoveryIndex,
        TwoFactorChallengePayload payload,
        DateTimeOffset now)
    {
        if (usedRecoveryCode)
            totp.RecoveryCodes.RemoveAt(matchedRecoveryIndex);
        else if (matchedStep is { } step)
            totp.LastUsedTimeStep = step;

        totp.LastVerifiedAt = now;
        totp.ConsumedChallenges.RemoveAll(c => c.ExpiresAt <= now);
        totp.ConsumedChallenges.Add(new ConsumedTwoFactorChallenge
        {
            ChallengeId = payload.ChallengeId,
            ExpiresAt = payload.ExpiresAt,
        });
        if (totp.ConsumedChallenges.Count > UserTotp.MaxConsumedChallenges)
            totp.ConsumedChallenges.RemoveRange(0, totp.ConsumedChallenges.Count - UserTotp.MaxConsumedChallenges);
    }

    private static IResult Failed() =>
        Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: SignInRules.TotpVerifyFailedTitle);
}
