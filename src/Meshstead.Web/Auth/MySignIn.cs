using System.Globalization;
using System.Security.Claims;
using Marten;
using Marten.Patching;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public sealed record ChangePassword(string CurrentPassword, string NewPassword);

public sealed record RenameSignIn(string Name, string Password);

public sealed record AddPassword(string Name, string Password);

/// <summary>
/// What every sign-in puts in its cookie, and what the Settings routes share: the sign-in time (so adding a password can ask for a recent
/// sign-in), the check of a current password, the one credential write, and signing this session in again afterwards.
/// </summary>
public static class SignIns
{
    /// <summary>Authentication methods reference value for password + TOTP sign-in sessions.</summary>
    public const string PasswordTotpAmr = "pwd+totp";

    /// <summary>The cookie's property holding when the person last proved who they are: ISO 8601 UTC, from <see cref="TimeProvider"/>.</summary>
    public const string SignedInAtItem = "meshstead.signed-in-at";

    /// <summary>How recent a sign-in adding a password needs.</summary>
    public static readonly TimeSpan RecentWindow = TimeSpan.FromMinutes(10);

    /// <summary>Cookie / session sliding expiration window.</summary>
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);

    /// <summary>Minimum interval between throttled <see cref="UserSession.LastSeenAt"/> bumps.</summary>
    public static readonly TimeSpan SessionTouchInterval = TimeSpan.FromMinutes(5);

    /// <summary>A password longer than this is refused without hashing; none can be stored (as the password sign-in does).</summary>
    private const int MaxTypedPassword = 128;

    /// <summary>The properties every sign-in issues its cookie with: signed in now, persistent unless told otherwise.</summary>
    public static AuthenticationProperties PropertiesNow(TimeProvider clock, bool persistent = true) =>
        PropertiesAt(clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture), persistent);

    private static AuthenticationProperties PropertiesAt(string signedInAt, bool persistent) =>
        new(new Dictionary<string, string?> { [SignedInAtItem] = signedInAt }) { IsPersistent = persistent };

    /// <summary>
    /// The sign-in time the request's authentication carries (the cookie's, which keeps it on renewal), as it was written; null when
    /// there is none.
    /// </summary>
    public static string? SignedInAt(HttpContext context) =>
        SessionProperties(context)?.Items.TryGetValue(SignedInAtItem, out var at) == true ? at : null;

    /// <summary>Whether the request's session is a remembered one (a persistent cookie); a session with no properties is not.</summary>
    public static bool IsPersistent(HttpContext context) => SessionProperties(context)?.IsPersistent ?? false;

    private static AuthenticationProperties? SessionProperties(HttpContext context) =>
        context.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Properties;

    /// <summary>True when the request's sign-in is at most <see cref="RecentWindow"/> old. No time, or one that does not parse, is long ago.</summary>
    public static bool SignedInRecently(HttpContext context, TimeProvider clock) =>
        SignedInAt(context) is { } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
        && clock.GetUtcNow() - at <= RecentWindow;

    /// <summary>
    /// The caller's own login, which every Settings route acts on; a 404 when there is none (a signed-in person always has one: the
    /// cookie came from it, and a removed login's cookie fails its stamp check).
    /// </summary>
    public static async Task<(ProblemDetails, MeshsteadUser?)> LoadLoginAsync(Person caller, UserManager<MeshsteadUser> users)
    {
        var login = await users.FindByIdAsync(caller.Id.ToString());
        return login is null ? (new ProblemDetails { Status = StatusCodes.Status404NotFound }, null) : (WolverineContinue.NoProblems, login);
    }

    /// <summary>A 403 while SSO-only mode is switched on, before anything else.</summary>
    public static Task<ProblemDetails> LocalAuthOnAsync(IQuerySession session, Guid orgId, CancellationToken ct) =>
        LocalAuthGate.CheckAsync(session, orgId, ct);

    /// <summary>
    /// True when <paramref name="password"/> is the login's current password, and then the failed-attempt count is cleared at once, so a
    /// rule that refuses the new value after it does not leave earlier typos counting. Every false does one hash verification, as the
    /// password sign-in's failures do: a login with no password and a locked login are checked against the dummy hash, so "none",
    /// "locked" and "wrong" take alike; a wrong one counts toward the lockout (<see cref="CountFailureAsync"/>). A password over 128
    /// characters is false without hashing.
    /// </summary>
    public static async Task<bool> IsCurrentPasswordAsync(UserManager<MeshsteadUser> users, IdentityDb db, MeshsteadUser login, string? password)
    {
        if (password is not { Length: <= MaxTypedPassword })
            return false;

        if (login.PasswordHash is null || await users.IsLockedOutAsync(login))
        {
            users.PasswordHasher.VerifyHashedPassword(new MeshsteadUser(), PasswordSignInEndpoint.DummyHash(users.PasswordHasher), password);
            return false;
        }

        if (await users.CheckPasswordAsync(login, password))
        {
            await ResetFailuresAsync(db, login);
            return true;
        }

        await CountFailureAsync(users, db, login);
        return false;
    }

    /// <summary>
    /// Counts a wrong password toward the lockout in one SQL update, as <see cref="UserManager{TUser}.AccessFailedAsync"/> would but
    /// atomically: the count goes up by one on the row itself, and the try that reaches the limit (5) sets the lockout end (15 minutes)
    /// and clears the count, as Identity does. Identity's own read-modify-write loses the count when wrong guesses arrive at once (each
    /// reads the same count; one write wins), which would stretch the lockout; here each guess counts. A new concurrency stamp, so a
    /// write holding the old row fails rather than overwriting the count.
    /// </summary>
    // The system clock, not TimeProvider: Identity's IsLockedOutAsync reads the lockout end against DateTimeOffset.UtcNow.
    public static Task CountFailureAsync(UserManager<MeshsteadUser> users, IdentityDb db, MeshsteadUser login)
    {
        var max = users.Options.Lockout.MaxFailedAccessAttempts;
        DateTimeOffset? until = DateTimeOffset.UtcNow.Add(users.Options.Lockout.DefaultLockoutTimeSpan);
        var stamp = Guid.NewGuid().ToString();
        var id = login.Id;
        return db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(set => set
            .SetProperty(u => u.LockoutEnd, u => u.AccessFailedCount + 1 >= max ? until : u.LockoutEnd)
            .SetProperty(u => u.AccessFailedCount, u => u.AccessFailedCount + 1 >= max ? 0 : u.AccessFailedCount + 1)
            .SetProperty(u => u.ConcurrencyStamp, stamp));
    }

    public static Task ResetFailuresAsync(IdentityDb db, Guid userId)
    {
        var stamp = Guid.NewGuid().ToString();
        return db.Users
            .Where(u => u.Id == userId && (u.AccessFailedCount != 0 || u.LockoutEnd != null))
            .ExecuteUpdateAsync(set => set
                .SetProperty(u => u.AccessFailedCount, 0)
                .SetProperty(u => u.LockoutEnd, (DateTimeOffset?)null)
                .SetProperty(u => u.ConcurrencyStamp, stamp));
    }

    internal static async Task ResetFailuresAsync(IdentityDb db, MeshsteadUser login)
    {
        var stamp = Guid.NewGuid().ToString();
        var updated = await db.Users
            .Where(u => u.Id == login.Id && (u.AccessFailedCount != 0 || u.LockoutEnd != null))
            .ExecuteUpdateAsync(set => set
                .SetProperty(u => u.AccessFailedCount, 0)
                .SetProperty(u => u.LockoutEnd, (DateTimeOffset?)null)
                .SetProperty(u => u.ConcurrencyStamp, stamp));
        if (updated > 0)
        {
            var entry = db.Entry(login);
            if (entry.State != EntityState.Detached)
            {
                entry.Property(u => u.AccessFailedCount).OriginalValue = 0;
                entry.Property(u => u.LockoutEnd).OriginalValue = null;
                entry.Property(u => u.ConcurrencyStamp).OriginalValue = stamp;
            }
            login.AccessFailedCount = 0;
            login.LockoutEnd = null;
            login.ConcurrencyStamp = stamp;
        }
    }

    public static Task<bool> IsLockedOutNowAsync(IdentityDb db, Guid userId) =>
        Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AnyAsync(
            db.Users,
            u => u.Id == userId && u.LockoutEnabled && u.LockoutEnd != null && u.LockoutEnd > DateTimeOffset.UtcNow);

    /// <summary>
    /// The one credential write (Global Constraints): the name, the new password's hash when there is one, a new security stamp and a
    /// cleared lockout, in one <see cref="UserManager{TUser}.UpdateAsync"/>, all or nothing. Null when it is written; otherwise the 409
    /// for a name another login has (Identity's check, or the unique index in a race) or the titled 500.
    /// </summary>
    public static async Task<IResult?> WriteAsync(UserManager<MeshsteadUser> users, MeshsteadUser login, string name, string? newPassword)
    {
        login.UserName = name;
        if (newPassword is not null)
            login.PasswordHash = users.PasswordHasher.HashPassword(login, newPassword);
        login.SecurityStamp = Guid.NewGuid().ToString("N");
        login.AccessFailedCount = 0;
        login.LockoutEnd = null;
        login.LockoutEnabled = true;

        bool duplicate = false;
        bool concurrency = false;
        try
        {
            var result = await users.UpdateAsync(login);
            if (result.Succeeded)
                return null;
            duplicate = result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.DuplicateUserName));
            concurrency = !duplicate && IsConcurrencyFailure(result);
        }
        catch (DbUpdateConcurrencyException)
        {
            concurrency = true;
        }
        catch (DbUpdateException e) when (StoreRaces.IsLostRace(e))
        {
            duplicate = true;
        }

        if (concurrency)
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: SignInRules.ConcurrencyConflictTitle);
        return duplicate
            ? Results.Problem(statusCode: StatusCodes.Status409Conflict, title: SignInRules.NameTakenTitle)
            : Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: PasswordRegisterEndpoint.WriteFailedTitle);
    }

    /// <summary>
    /// After a credential write: this session is signed in again, with the new stamp, its own persistence and amr "pwd" (the person now
    /// has a password), and the person's open chats are closed once the answer is sent (<see cref="CloseChatsOnceSent"/>; other
    /// sessions' cookies stop working within the stamp interval).
    /// </summary>
    public static async Task SignInAgainAsync(HttpContext context, SignInManager<MeshsteadUser> signIn, ConnectionRegistry connections,
        MeshsteadUser login, AuthenticationProperties properties)
    {
        await signIn.SignInWithClaimsAsync(login, properties, [new Claim("amr", "pwd")]);
        CloseChatsOnceSent(context, connections, login.PersonId);
    }

    /// <summary>
    /// Creates a new <see cref="UserSession"/> in Marten before issuing the sign-in cookie carrying <c>meshstead:sid</c> and <c>amr</c>.
    /// </summary>
    public static async Task<Guid> SignInNewSessionAsync(
        HttpContext context,
        IDocumentStore store,
        SignInManager<MeshsteadUser> signIn,
        MeshsteadUser login,
        Guid orgId,
        string amr,
        TimeProvider clock,
        bool persistent = true,
        CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var sid = Guid.NewGuid();
        var doc = new UserSession
        {
            Id = sid,
            OrgId = orgId,
            PersonId = login.PersonId,
            SignInMethod = amr,
            DeviceLabel = DeviceLabelParser.Parse(context.Request.Headers.UserAgent.ToString()),
            IsPersistent = persistent,
            CreatedAt = now,
            LastSeenAt = now,
            ExpiresAt = now + SessionLifetime,
        };

        await using (var s = store.LightweightSession())
        {
            s.Insert(doc);
            await s.SaveChangesAsync(ct);
        }

        await signIn.SignInWithClaimsAsync(
            login,
            PropertiesNow(clock, persistent),
            [new Claim("amr", amr), new Claim(ClaimsPrincipalExtensions.SessionIdClaim, sid.ToString("D"))]);
        return sid;
    }

    /// <summary>
    /// Refreshes ONLY <c>meshstead.signed-in-at</c> for step-up re-verification, keeping the current <c>meshstead:sid</c>, <c>amr</c>,
    /// and cookie persistence intact without rotating the security stamp or revoking other sessions.
    /// </summary>
    public static Task RefreshRecentSignInAsync(
        HttpContext context,
        SignInManager<MeshsteadUser> signIn,
        MeshsteadUser login,
        TimeProvider clock,
        string fallbackAmr = "pwd")
    {
        var amr = context.User.FindFirstValue("amr") ?? fallbackAmr;
        List<Claim> claims = [new Claim("amr", amr)];
        if (context.User.GetSessionId() is { } sid)
            claims.Add(new Claim(ClaimsPrincipalExtensions.SessionIdClaim, sid.ToString("D")));

        return signIn.SignInWithClaimsAsync(login, PropertiesNow(clock, IsPersistent(context)), claims);
    }

    /// <summary>
    /// After a credential change or sign-out-others: revokes all other <see cref="UserSession"/>s for the person (or revokes all and
    /// mints a fresh session if the caller holds a pre-upgrade/test cookie without <c>meshstead:sid</c>), re-signs in this session
    /// preserving <c>sid</c>, <c>amr</c>, persistence, and optionally <c>SignedInAt</c>, and closes open chats once the response sends.
    /// </summary>
    public static async Task<int> SignInAgainAfterCredentialChangeAsync(
        HttpContext context,
        IDocumentStore store,
        SignInManager<MeshsteadUser> signIn,
        ConnectionRegistry connections,
        MeshsteadUser login,
        Guid orgId,
        TimeProvider clock,
        bool keepTime,
        string? overrideAmr = null,
        CancellationToken ct = default)
    {
        var currentSid = context.User.GetSessionId();
        var amr = overrideAmr ?? context.User.FindFirstValue("amr") ?? "pwd";
        var now = clock.GetUtcNow();
        var persistent = IsPersistent(context);
        int revokedCount;

        await using (var s = store.LightweightSession())
        {
            if (currentSid is { } sid)
            {
                revokedCount = await Marten.QueryableExtensions.CountAsync(
                    s.Query<UserSession>(), x => x.PersonId == login.PersonId && x.Id != sid, ct);
                s.DeleteWhere<UserSession>(x => x.PersonId == login.PersonId && x.Id != sid);
                s.Patch<UserSession>(x => x.Id == sid && x.PersonId == login.PersonId)
                    .Set(x => x.SignInMethod, amr);
            }
            else
            {
                revokedCount = await Marten.QueryableExtensions.CountAsync(
                    s.Query<UserSession>(), x => x.PersonId == login.PersonId, ct);
                s.DeleteWhere<UserSession>(x => x.PersonId == login.PersonId);
                var freshSid = Guid.NewGuid();
                s.Insert(new UserSession
                {
                    Id = freshSid,
                    OrgId = orgId,
                    PersonId = login.PersonId,
                    SignInMethod = amr,
                    DeviceLabel = DeviceLabelParser.Parse(context.Request.Headers.UserAgent.ToString()),
                    IsPersistent = persistent,
                    CreatedAt = now,
                    LastSeenAt = now,
                    ExpiresAt = now + SessionLifetime,
                });
                currentSid = freshSid;
            }
            await s.SaveChangesAsync(ct);
        }

        List<Claim> claims = [new Claim("amr", amr), new Claim(ClaimsPrincipalExtensions.SessionIdClaim, currentSid.Value.ToString("D"))];
        await signIn.SignInWithClaimsAsync(login, PropertiesAgain(context, clock, keepTime), claims);
        CloseChatsOnceSent(context, connections, login.PersonId);
        return revokedCount;
    }

    public static async Task DeleteAllUserSessionsAsync(IDocumentStore store, Guid personId, CancellationToken ct = default)
    {
        await using var s = store.LightweightSession();
        s.DeleteWhere<UserSession>(x => x.PersonId == personId);
        await s.SaveChangesAsync(ct);
    }

    public static async Task DeleteUserSessionAsync(IDocumentStore store, Guid sessionId, CancellationToken ct = default)
    {
        await using var s = store.LightweightSession();
        s.Delete<UserSession>(sessionId);
        await s.SaveChangesAsync(ct);
    }

    public static bool IsConcurrencyFailure(IdentityResult result) =>
        result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure));

    /// <summary>
    /// Closes the person's open chats after this response has been sent, not before: closed earlier, this tab's hub reconnects at once
    /// with the old cookie, the stamp check refuses it and signs it out, and that answer's cookie deletion lands after the new cookie,
    /// signing out the very session that just set the password. Once the response is sent, the new cookie is in the browser first.
    /// </summary>
    public static void CloseChatsOnceSent(HttpContext context, ConnectionRegistry connections, Guid person) =>
        context.Response.OnCompleted(() =>
        {
            connections.AbortPerson(person);
            return Task.CompletedTask;
        });

    /// <summary>
    /// The properties a Settings re-sign-in issues its cookie with: the session's own persistence (a passkey's session cookie stays one),
    /// and either a fresh sign-in time (a change or rename, which proved the password) or this session's own (adding a password, which
    /// proved nothing new).
    /// </summary>
    public static AuthenticationProperties PropertiesAgain(HttpContext context, TimeProvider clock, bool keepTime) =>
        keepTime && SignedInAt(context) is { } at
            ? PropertiesAt(at, IsPersistent(context))
            : PropertiesNow(clock, IsPersistent(context));

    /// <summary>A name another login has (without regard to case); the caller's own does not count.</summary>
    public static async Task<bool> IsTakenAsync(UserManager<MeshsteadUser> users, MeshsteadUser login, string name) =>
        await users.FindByNameAsync(name) is { } other && other.Id != login.Id;

    public static ProblemDetails Problem(int status, string title) => new() { Status = status, Title = title };

    public static IResult Refused(int status, string title) => Results.Problem(statusCode: status, title: title);
}

public static class ChangePasswordEndpoint
{
    public static Task<ProblemDetails> BeforeAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        SignIns.LocalAuthOnAsync(session, caller.OrgId, ct);

    public static Task<(ProblemDetails, MeshsteadUser?)> LoadAsync([NotBody] Person caller, UserManager<MeshsteadUser> users) =>
        SignIns.LoadLoginAsync(caller, users);

    /// <summary>
    /// Changes the caller's password: the current one must match (a login with no password, a locked one and a wrong password are the
    /// same titled 400, and a wrong one counts toward the lockout), then the new one is checked against the sign-in name. One write (new
    /// hash, new stamp), the person's open chats closed, and this session signed in again with a fresh sign-in time (its persistence kept): 204.
    /// </summary>
    // Idiom deviation: the 400 for a wrong current password is decided by the check itself, which writes (the failed-attempt count), and
    // the 409/500 by Identity's write, so it is an IResult (skill wolverine-http-return-types, decision table, last row).
    [EnableRateLimiting(PasswordRateLimit.Policy)]
    [WolverinePost("/api/me/password")]
    public static async Task<(IResult, OutgoingMessages)> Post(ChangePassword cmd, [NotBody] Person caller, [NotBody] MeshsteadUser login,
        IDocumentStore store, UserManager<MeshsteadUser> users, IdentityDb db,
        SignInManager<MeshsteadUser> signIn, ConnectionRegistry connections, HttpContext context, TimeProvider clock, CancellationToken ct)
    {
        if (!await SignIns.IsCurrentPasswordAsync(users, db, login, cmd.CurrentPassword))
            return (SignIns.Refused(StatusCodes.Status400BadRequest, SignInRules.WrongCurrentTitle), []);

        var name = login.UserName!;
        if (SignInRules.PasswordProblem(cmd.NewPassword, name) is { } problem)
            return (SignIns.Refused(StatusCodes.Status400BadRequest, problem), []);

        if (await SignIns.WriteAsync(users, login, name, cmd.NewPassword) is { } failed)
            return (failed, []);

        var currentAmr = context.User.FindFirstValue("amr");
        var nextAmr = currentAmr == SignIns.PasswordTotpAmr ? SignIns.PasswordTotpAmr : "pwd";
        await SignIns.SignInAgainAfterCredentialChangeAsync(context, store, signIn, connections, login, caller.OrgId, clock,
            keepTime: false, overrideAmr: nextAmr, ct: ct);
        return (Results.NoContent(), [new NotifySecurityEvent(caller.OrgId, caller.Id, SecurityAlertKind.PasswordSet)]);
    }
}

public static class RenameSignInEndpoint
{
    public static Task<ProblemDetails> BeforeAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        SignIns.LocalAuthOnAsync(session, caller.OrgId, ct);

    public static Task<(ProblemDetails, MeshsteadUser?)> LoadAsync([NotBody] Person caller, UserManager<MeshsteadUser> users) =>
        SignIns.LoadLoginAsync(caller, users);

    /// <summary>
    /// Renames the caller's sign-in: the password must match (as for a change: none, locked and wrong are one titled 400), then the name
    /// rules (400, or 409 when another login has it) and the password may not be the new name. One write (the name and a new stamp), the
    /// person's open chats closed, and this session signed in again with a fresh sign-in time (its persistence kept): 204.
    /// </summary>
    // Idiom deviation: as ChangePasswordEndpoint.Post (the check writes the failed-attempt count, the write decides the 409/500).
    [EnableRateLimiting(PasswordRateLimit.Policy)]
    [WolverinePost("/api/me/sign-in-name")]
    public static async Task<IResult> Post(RenameSignIn cmd, [NotBody] Person caller, [NotBody] MeshsteadUser login,
        IDocumentStore store, UserManager<MeshsteadUser> users, IdentityDb db,
        SignInManager<MeshsteadUser> signIn, ConnectionRegistry connections, HttpContext context, TimeProvider clock, CancellationToken ct)
    {
        if (!await SignIns.IsCurrentPasswordAsync(users, db, login, cmd.Password))
            return SignIns.Refused(StatusCodes.Status400BadRequest, SignInRules.WrongCurrentTitle);

        if (SignInRules.NameProblem(cmd.Name) is { } nameProblem)
            return SignIns.Refused(StatusCodes.Status400BadRequest, nameProblem);
        var name = SignInRules.Normalize(cmd.Name!);
        if (await SignIns.IsTakenAsync(users, login, name))
            return SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.NameTakenTitle);
        if (string.Equals(cmd.Password, name, StringComparison.OrdinalIgnoreCase))
            return SignIns.Refused(StatusCodes.Status400BadRequest, SignInRules.PasswordIsNameTitle);

        if (await SignIns.WriteAsync(users, login, name, newPassword: null) is { } failed)
            return failed;

        var currentAmr = context.User.FindFirstValue("amr");
        var nextAmr = currentAmr == SignIns.PasswordTotpAmr ? SignIns.PasswordTotpAmr : "pwd";
        await SignIns.SignInAgainAfterCredentialChangeAsync(context, store, signIn, connections, login, caller.OrgId, clock,
            keepTime: false, overrideAmr: nextAmr, ct: ct);
        return Results.NoContent();
    }
}

public static class AddPasswordEndpoint
{
    public static Task<ProblemDetails> BeforeAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        SignIns.LocalAuthOnAsync(session, caller.OrgId, ct);

    public static Task<(ProblemDetails, MeshsteadUser?)> LoadAsync([NotBody] Person caller, UserManager<MeshsteadUser> users) =>
        SignIns.LoadLoginAsync(caller, users);

    /// <summary>
    /// Every rule, before anything is written: a login that has a password is the 409 (change it instead); a sign-in more than ten minutes
    /// old, or one with no time, is the 403 (nothing else here proves who is asking); then the name rules (400, or 409 when another login
    /// has it) and the password rules against that name (400).
    /// </summary>
    public static async Task<ProblemDetails> ValidateAsync(AddPassword cmd, [NotBody] MeshsteadUser login, HttpContext context, TimeProvider clock,
        UserManager<MeshsteadUser> users)
    {
        if (login.PasswordHash is not null)
            return SignIns.Problem(StatusCodes.Status409Conflict, SignInRules.AlreadyHasPasswordTitle);
        if (!SignIns.SignedInRecently(context, clock))
            return SignIns.Problem(StatusCodes.Status403Forbidden, SignInRules.NotRecentTitle);

        if (SignInRules.NameProblem(cmd.Name) is { } nameProblem)
            return SignIns.Problem(StatusCodes.Status400BadRequest, nameProblem);
        var name = SignInRules.Normalize(cmd.Name!);
        if (await SignIns.IsTakenAsync(users, login, name))
            return SignIns.Problem(StatusCodes.Status409Conflict, SignInRules.NameTakenTitle);
        if (SignInRules.PasswordProblem(cmd.Password, name) is { } passwordProblem)
            return SignIns.Problem(StatusCodes.Status400BadRequest, passwordProblem);

        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Sets the name and password in one write (with a new stamp), closes the person's open chats, and signs this session in again with
    /// amr "pwd" and the original sign-in time and persistence kept: adding a password proves nothing new, so it must not start the ten minutes again. 204.
    /// </summary>
    // Idiom deviation: the 409/500 are decided by Identity's write itself, so it is an IResult (skill wolverine-http-return-types, decision
    // table, last row).
    [EnableRateLimiting(PasswordRateLimit.Policy)]
    [WolverinePost("/api/me/password/new")]
    public static async Task<(IResult, OutgoingMessages)> Post(AddPassword cmd, [NotBody] Person caller, [NotBody] MeshsteadUser login,
        IDocumentStore store, UserManager<MeshsteadUser> users,
        SignInManager<MeshsteadUser> signIn, ConnectionRegistry connections, HttpContext context, TimeProvider clock, CancellationToken ct)
    {
        if (await SignIns.WriteAsync(users, login, SignInRules.Normalize(cmd.Name), cmd.Password) is { } failed)
            return (failed, []);

        await SignIns.SignInAgainAfterCredentialChangeAsync(context, store, signIn, connections, login, caller.OrgId, clock,
            keepTime: true, overrideAmr: "pwd", ct: ct);
        return (Results.NoContent(), [new NotifySecurityEvent(caller.OrgId, caller.Id, SecurityAlertKind.PasswordSet)]);
    }
}
