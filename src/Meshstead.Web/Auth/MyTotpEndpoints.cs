using System.Security.Claims;
using System.Security.Cryptography;
using JasperFx;
using Marten;
using Marten.Exceptions;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public sealed record TotpSetupStarted(string Secret, string FormattedSecret, string OtpAuthUri, DateTimeOffset ExpiresAt);

public sealed record ConfirmTotpSetup(string? Code);

public sealed record TotpSetupConfirmed(IReadOnlyList<string> RecoveryCodes, DateTimeOffset EnabledAt);

public sealed record RegenerateTotpRecoveryCodes(string? Code);

public sealed record TotpRecoveryCodesRegenerated(IReadOnlyList<string> RecoveryCodes, DateTimeOffset GeneratedAt);

public sealed record DisableTotp(string? Code);

public sealed record TotpSetupContext(MeshsteadUser Login, Organization? Org, UserTotp? ExistingTotp);

internal static class TotpEndpointHelpers
{
    internal const int MaxCodeLength = 64;
    internal static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(15);

    internal static void SetNoStoreHeaders(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
    }

    internal static async Task<bool> RotateSecurityStampAsync(
        UserManager<MeshsteadUser> users,
        IdentityDb db,
        MeshsteadUser login)
    {
        login.SecurityStamp = Guid.NewGuid().ToString("N");
        login.AccessFailedCount = 0;
        login.LockoutEnd = null;

        try
        {
            var result = await users.UpdateAsync(login);
            if (result.Succeeded)
                return true;

            if (!SignIns.IsConcurrencyFailure(result))
                return false;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Retry once with the latest concurrency stamp below.
        }

        var reloaded = await users.FindByIdAsync(login.Id.ToString());
        if (reloaded is null)
            return false;

        reloaded.SecurityStamp = login.SecurityStamp;
        reloaded.AccessFailedCount = 0;
        reloaded.LockoutEnd = null;
        try
        {
            var retry = await users.UpdateAsync(reloaded);
            if (!retry.Succeeded)
                return false;

            login.ConcurrencyStamp = reloaded.ConcurrencyStamp;
            await SignIns.ResetFailuresAsync(db, login.Id);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }
}

public static class TotpSetupStartEndpoint
{
    public static Task<ProblemDetails> BeforeAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        LocalAuthGate.CheckAsync(session, caller.OrgId, ct);

    public static async Task<(ProblemDetails, TotpSetupContext?)> LoadAsync(
        [NotBody] Person caller,
        UserManager<MeshsteadUser> users,
        IQuerySession session,
        CancellationToken ct)
    {
        var login = await users.FindByIdAsync(caller.Id.ToString());
        if (login is null)
            return (SignIns.Problem(StatusCodes.Status404NotFound, "Account not found."), null);

        var batch = session.CreateBatchQuery();
        var orgRead = batch.Load<Organization>(caller.OrgId);
        var totpRead = batch.Load<UserTotp>(caller.Id);
        await batch.Execute(ct);

        return (WolverineContinue.NoProblems, new TotpSetupContext(login, await orgRead, await totpRead));
    }

    public static ProblemDetails Validate(
        [NotBody] TotpSetupContext ctx,
        HttpContext context,
        TimeProvider clock)
    {
        if (!SignIns.SignedInRecently(context, clock))
            return SignIns.Problem(StatusCodes.Status403Forbidden, SignInRules.NotRecentReverifyTitle);
        if (ctx.Login.PasswordHash is null)
            return SignIns.Problem(StatusCodes.Status409Conflict, SignInRules.TotpRequiresPasswordTitle);
        if (ctx.ExistingTotp is { Enabled: true })
            return SignIns.Problem(StatusCodes.Status409Conflict, SignInRules.TotpAlreadyEnabledTitle);

        return WolverineContinue.NoProblems;
    }

    // Idiom deviation: opens a manual LightweightSession so restarting an unconfirmed pending setup on a
    // .UseOptimisticConcurrency(true) document reads and updates the live mt_version cleanly without 409/stale upsert bugs.
    [EnableRateLimiting(PasswordRateLimit.Policy)]
    [WolverinePost("/api/me/totp/setup")]
    public static async Task<IResult> Post(
        [NotBody] Person caller,
        [NotBody] TotpSetupContext ctx,
        IDocumentStore store,
        ITotpSecretProtector protector,
        HttpContext context,
        TimeProvider clock,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var expiresAt = now + TotpEndpointHelpers.PendingLifetime;
        var secretBytes = TotpAuthenticator.GenerateSecret();
        string base32Secret;
        string protectedSecret;
        try
        {
            base32Secret = TotpAuthenticator.EncodeBase32(secretBytes);
            protectedSecret = protector.Protect(caller.Id, secretBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }

        await using var w = store.LightweightSession();
        var totp = await w.LoadAsync<UserTotp>(caller.Id, ct);
        if (totp is { Enabled: true })
            return SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.TotpAlreadyEnabledTitle);

        if (totp is null)
        {
            totp = new UserTotp
            {
                Id = caller.Id,
                PersonId = caller.Id,
                OrgId = caller.OrgId,
            };
        }

        totp.OrgId = caller.OrgId;
        totp.PersonId = caller.Id;
        totp.Enabled = false;
        totp.ProtectedSecret = null;
        totp.PendingProtectedSecret = protectedSecret;
        totp.PendingCreatedAt = now;
        totp.PendingExpiresAt = expiresAt;
        totp.RecoveryCodes = [];
        totp.ConsumedChallenges = [];
        w.Store(totp);

        try
        {
            await w.SaveChangesAsync(ct);
        }
        catch (ConcurrencyException)
        {
            return SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.ConcurrencyConflictTitle);
        }

        var rawAccount = !string.IsNullOrWhiteSpace(ctx.Login.UserName) && SignInRules.HasChosenName(ctx.Login)
            ? ctx.Login.UserName
            : (!string.IsNullOrWhiteSpace(caller.Email) ? caller.Email : caller.DisplayName);

        var otpAuthUri = TotpAuthenticator.BuildOtpAuthUri(ctx.Org?.Name, rawAccount, base32Secret);
        TotpEndpointHelpers.SetNoStoreHeaders(context);
        return Results.Ok(new TotpSetupStarted(
            base32Secret,
            TotpAuthenticator.FormatSecretForDisplay(base32Secret),
            otpAuthUri,
            expiresAt));
    }
}

public static class TotpConfirmSetupEndpoint
{
    public static Task<ProblemDetails> BeforeAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        LocalAuthGate.CheckAsync(session, caller.OrgId, ct);

    public static Task<(ProblemDetails, MeshsteadUser?)> LoadAsync([NotBody] Person caller, UserManager<MeshsteadUser> users) =>
        SignIns.LoadLoginAsync(caller, users);

    public static ProblemDetails Validate(
        [NotBody] MeshsteadUser login,
        HttpContext context,
        TimeProvider clock)
    {
        if (!SignIns.SignedInRecently(context, clock))
            return SignIns.Problem(StatusCodes.Status403Forbidden, SignInRules.NotRecentReverifyTitle);
        if (login.PasswordHash is null)
            return SignIns.Problem(StatusCodes.Status409Conflict, SignInRules.TotpRequiresPasswordTitle);

        return WolverineContinue.NoProblems;
    }

    // Idiom deviation: optimistic-concurrency commit on UserTotp and EF Core security-stamp rotation run in order
    // so failure returns 400/409 without promoting TOTP or leaving a stale SecurityStamp.
    [EnableRateLimiting(PasswordRateLimit.Policy)]
    [WolverinePost("/api/me/totp/confirm")]
    public static async Task<(IResult, OutgoingMessages)> Post(
        ConfirmTotpSetup cmd,
        [NotBody] Person caller,
        [NotBody] MeshsteadUser login,
        IDocumentStore store,
        ITotpSecretProtector protector,
        UserManager<MeshsteadUser> users,
        IdentityDb db,
        SignInManager<MeshsteadUser> signIn,
        ConnectionRegistry connections,
        HttpContext context,
        TimeProvider clock,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var w = store.LightweightSession();
        var totp = await w.LoadAsync<UserTotp>(caller.Id, ct);
        if (totp is { Enabled: true })
            return (SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.TotpAlreadyEnabledTitle), []);

        if (totp?.PendingProtectedSecret is null || totp.PendingExpiresAt is null || totp.PendingExpiresAt <= now)
        {
            if (totp is not null && !totp.Enabled)
            {
                w.Delete<UserTotp>(caller.Id);
                try
                {
                    await w.SaveChangesAsync(ct);
                }
                catch (NonExistentDocumentException)
                {
                    // Already removed concurrently.
                }
                catch (ConcurrencyException)
                {
                    return (SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.ConcurrencyConflictTitle), []);
                }
            }

            return (SignIns.Refused(StatusCodes.Status400BadRequest, SignInRules.TotpSetupExpiredTitle), []);
        }

        var candidate = cmd.Code is { Length: <= TotpEndpointHelpers.MaxCodeLength } raw ? raw : null;
        TotpVerifyOutcome outcome = TotpVerifyOutcome.InvalidCode;
        if (protector.TryUnprotect(caller.Id, totp.PendingProtectedSecret, out var secretBytes))
        {
            try
            {
                if (secretBytes.Length == TotpAuthenticator.SecretByteLength)
                    outcome = TotpAuthenticator.Verify(secretBytes, candidate, now);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secretBytes);
            }
        }

        if (!outcome.IsMatch || outcome.MatchedStep is not { } matchedStep)
        {
            await SignIns.CountFailureAsync(users, db, login);
            return (SignIns.Refused(StatusCodes.Status400BadRequest, SignInRules.InvalidTotpCodeTitle), []);
        }

        var (displayCodes, hashes) = TotpRecoveryCodes.GenerateSet();
        totp.ProtectedSecret = totp.PendingProtectedSecret;
        totp.PendingProtectedSecret = null;
        totp.PendingCreatedAt = null;
        totp.PendingExpiresAt = null;
        totp.Enabled = true;
        totp.EnabledAt = now;
        totp.RecoveryCodesGeneratedAt = now;
        totp.LastUsedTimeStep = matchedStep;
        totp.LastVerifiedAt = now;
        totp.RecoveryCodes = hashes;
        totp.ConsumedChallenges = [];
        w.Update(totp);

        try
        {
            await w.SaveChangesAsync(ct);
        }
        catch (NonExistentDocumentException)
        {
            return (SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.ConcurrencyConflictTitle), []);
        }
        catch (ConcurrencyException)
        {
            return (SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.ConcurrencyConflictTitle), []);
        }

        if (!await TotpEndpointHelpers.RotateSecurityStampAsync(users, db, login))
            return (SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.ConcurrencyConflictTitle), []);

        await SignIns.ResetFailuresAsync(db, login.Id);

        var currentAmr = context.User.FindFirstValue("amr");
        var nextAmr = currentAmr is null or "pwd" ? SignIns.PasswordTotpAmr : currentAmr;
        await SignIns.SignInAgainAfterCredentialChangeAsync(context, store, signIn, connections, login, caller.OrgId, clock,
            keepTime: true, overrideAmr: nextAmr, ct: ct);

        TotpEndpointHelpers.SetNoStoreHeaders(context);
        return (
            Results.Ok(new TotpSetupConfirmed(displayCodes, now)),
            [new NotifySecurityEvent(caller.OrgId, caller.Id, SecurityAlertKind.TotpEnabled)]);
    }
}

public static class TotpRegenerateRecoveryCodesEndpoint
{
    public static Task<ProblemDetails> BeforeAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        LocalAuthGate.CheckAsync(session, caller.OrgId, ct);

    public static Task<(ProblemDetails, MeshsteadUser?)> LoadAsync([NotBody] Person caller, UserManager<MeshsteadUser> users) =>
        SignIns.LoadLoginAsync(caller, users);

    public static ProblemDetails Validate(HttpContext context, TimeProvider clock) =>
        SignIns.SignedInRecently(context, clock)
            ? WolverineContinue.NoProblems
            : SignIns.Problem(StatusCodes.Status403Forbidden, SignInRules.NotRecentReverifyTitle);

    // Idiom deviation: requires a live 6-digit TOTP check and optimistic-concurrency commit on UserTotp.
    [EnableRateLimiting(PasswordRateLimit.Policy)]
    [WolverinePost("/api/me/totp/recovery-codes/regenerate")]
    public static async Task<(IResult, OutgoingMessages)> Post(
        RegenerateTotpRecoveryCodes cmd,
        [NotBody] Person caller,
        [NotBody] MeshsteadUser login,
        IDocumentStore store,
        ITotpSecretProtector protector,
        UserManager<MeshsteadUser> users,
        IdentityDb db,
        HttpContext context,
        TimeProvider clock,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var w = store.LightweightSession();
        var totp = await w.LoadAsync<UserTotp>(caller.Id, ct);
        if (totp is not { Enabled: true, ProtectedSecret: { Length: > 0 } protectedSecret })
            return (SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.TotpNotEnabledTitle), []);

        var candidate = cmd.Code is { Length: <= TotpEndpointHelpers.MaxCodeLength } raw ? raw : null;
        TotpVerifyOutcome outcome = TotpVerifyOutcome.InvalidCode;
        if (protector.TryUnprotect(caller.Id, protectedSecret, out var secretBytes))
        {
            try
            {
                if (secretBytes.Length == TotpAuthenticator.SecretByteLength)
                    outcome = TotpAuthenticator.Verify(secretBytes, candidate, now, totp.LastUsedTimeStep);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secretBytes);
            }
        }

        if (outcome.IsReplayed)
            return (SignIns.Refused(StatusCodes.Status400BadRequest, SignInRules.TotpCodeJustUsedTitle), []);

        if (!outcome.IsMatch || outcome.MatchedStep is not { } matchedStep)
        {
            await SignIns.CountFailureAsync(users, db, login);
            return (SignIns.Refused(StatusCodes.Status400BadRequest, SignInRules.InvalidTotpCodeTitle), []);
        }

        var (displayCodes, hashes) = TotpRecoveryCodes.GenerateSet();
        totp.RecoveryCodes = hashes;
        totp.RecoveryCodesGeneratedAt = now;
        totp.LastUsedTimeStep = matchedStep;
        totp.LastVerifiedAt = now;
        w.Update(totp);

        try
        {
            await w.SaveChangesAsync(ct);
        }
        catch (NonExistentDocumentException)
        {
            return (SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.ConcurrencyConflictTitle), []);
        }
        catch (ConcurrencyException)
        {
            return (SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.ConcurrencyConflictTitle), []);
        }

        await SignIns.ResetFailuresAsync(db, login.Id);
        TotpEndpointHelpers.SetNoStoreHeaders(context);
        return (
            Results.Ok(new TotpRecoveryCodesRegenerated(displayCodes, now)),
            [new NotifySecurityEvent(caller.OrgId, caller.Id, SecurityAlertKind.TotpRecoveryCodesRegenerated)]);
    }
}

public static class TotpDisableEndpoint
{
    public static Task<(ProblemDetails, MeshsteadUser?)> LoadAsync([NotBody] Person caller, UserManager<MeshsteadUser> users) =>
        SignIns.LoadLoginAsync(caller, users);

    public static ProblemDetails Validate(HttpContext context, TimeProvider clock) =>
        SignIns.SignedInRecently(context, clock)
            ? WolverineContinue.NoProblems
            : SignIns.Problem(StatusCodes.Status403Forbidden, SignInRules.NotRecentReverifyTitle);

    /// <summary>
    /// Disables TOTP after verifying a live 6-digit TOTP code or recovery code (recovery codes succeed even if
    /// <see cref="UserTotp.ProtectedSecret"/> is null or unreadable). Intentionally allowed even under <c>SsoOnly</c>.
    /// Uses a version-checked SQL delete so concurrent regeneration cannot silently lose to disable.
    /// </summary>
    // Idiom deviation: performs a version-checked SQL delete and EF Core stamp rotation inside the handler.
    [EnableRateLimiting(PasswordRateLimit.Policy)]
    [WolverinePost("/api/me/totp/disable")]
    public static async Task<(IResult, OutgoingMessages)> Post(
        DisableTotp cmd,
        [NotBody] Person caller,
        [NotBody] MeshsteadUser login,
        IDocumentStore store,
        ITotpSecretProtector protector,
        UserManager<MeshsteadUser> users,
        IdentityDb db,
        SignInManager<MeshsteadUser> signIn,
        ConnectionRegistry connections,
        HttpContext context,
        TimeProvider clock,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var w = store.LightweightSession();
        var totp = await w.LoadAsync<UserTotp>(caller.Id, ct);
        if (totp is not { Enabled: true })
            return (SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.TotpNotEnabledTitle), []);

        var meta = await w.MetadataForAsync(totp, ct);
        if (meta is null)
            return (SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.ConcurrencyConflictTitle), []);

        var expectedVersion = meta.CurrentVersion;
        var candidate = cmd.Code is { Length: <= TotpEndpointHelpers.MaxCodeLength } raw ? raw : null;
        var matched = false;
        var replayed = false;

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
                        matched = outcome.IsMatch;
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
            matched = TotpRecoveryCodes.TryMatch(totp.RecoveryCodes, candidate, out _);
        }

        if (replayed)
            return (SignIns.Refused(StatusCodes.Status400BadRequest, SignInRules.TotpCodeJustUsedTitle), []);

        if (!matched)
        {
            await SignIns.CountFailureAsync(users, db, login);
            return (SignIns.Refused(StatusCodes.Status400BadRequest, SignInRules.InvalidTotpOrRecoveryCodeTitle), []);
        }

        var deleteCmd = new NpgsqlCommand($$"""
            delete from {{store.Options.DatabaseSchemaName}}.mt_doc_usertotp
            where id = @id and mt_version = @version
            """);
        deleteCmd.Parameters.AddWithValue("id", caller.Id);
        deleteCmd.Parameters.AddWithValue("version", expectedVersion);
        if (await w.ExecuteAsync(deleteCmd, ct) != 1)
            return (SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.ConcurrencyConflictTitle), []);

        if (!await TotpEndpointHelpers.RotateSecurityStampAsync(users, db, login))
            return (SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.ConcurrencyConflictTitle), []);
        await SignIns.ResetFailuresAsync(db, login.Id);

        var currentAmr = context.User.FindFirstValue("amr");
        var nextAmr = currentAmr == SignIns.PasswordTotpAmr ? "pwd" : currentAmr;
        await SignIns.SignInAgainAfterCredentialChangeAsync(context, store, signIn, connections, login, caller.OrgId, clock,
            keepTime: true, overrideAmr: nextAmr, ct: ct);

        TwoFactorChallengeCookie.Clear(context);
        return (Results.NoContent(), [new NotifySecurityEvent(caller.OrgId, caller.Id, SecurityAlertKind.TotpDisabled)]);
    }
}
