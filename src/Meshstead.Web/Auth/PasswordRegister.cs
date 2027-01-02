using Marten;
using Meshstead.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Meshstead.Core.SystemMail;
using Meshstead.Identity;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public sealed record CompletePasswordRegistration(string InviteCode, string? Name, string Password, string? TimeZone = null, string? Email = null);

/// <summary>Who the registration writes: the person's login if they have one, and the sign-in name the password is set under.</summary>
public sealed record PasswordTarget(MeshsteadUser? Login, string Name);

public static class PasswordRegisterEndpoint
{
    /// <summary>The title of the 500 when Identity cannot write the login; the invite is then left usable.</summary>
    public const string WriteFailedTitle = "Could not save the password.";

    /// <summary>
    /// The invite the code names, if it can still be used; otherwise the 403 <see cref="Invites.InvalidInvite"/>, before any rule.
    /// The route is anonymous: the invite code, not a caller, says who is registering.
    /// </summary>
    public static Task<(ProblemDetails, UsableInvite?)> LoadAsync(CompletePasswordRegistration cmd, IQuerySession session, TimeProvider clock, CancellationToken ct) =>
        Invites.GateAsync(session, cmd.InviteCode, clock.GetUtcNow(), ct);

    /// <summary>
    /// Every rule, before anything is written. A person whose login has a chosen name keeps it (a name sent is ignored); otherwise the
    /// name is required: the name rule's 400, or the 409 when another login has it (without regard to case). Then the password, against
    /// that name: its rule's 400. Nothing typed is logged or echoed.
    /// </summary>
    public static async Task<(ProblemDetails, PasswordTarget?)> ValidateAsync(CompletePasswordRegistration cmd, [NotBody] UsableInvite invite,
        UserManager<MeshsteadUser> users, IQuerySession session, CancellationToken ct)
    {
        if (!invite.Invite.IsRecovery)
        {
            var gate = await LocalAuthGate.CheckAsync(session, invite.Person.OrgId, ct);
            if (!ReferenceEquals(gate, WolverineContinue.NoProblems))
                return (gate, null);

            if (string.IsNullOrWhiteSpace(invite.Person.Email) && !string.IsNullOrWhiteSpace(cmd.Email))
            {
                if (!Person.IsValidEmail(cmd.Email))
                    return (Refusals.BadRequest("Please enter a valid email address."), null);
                var trimmedEmail = cmd.Email.Trim();
                var taken = await Marten.QueryableExtensions.AnyAsync(
                    session.Query<Person>(),
                    p => p.OrgId == invite.Person.OrgId && p.Id != invite.Person.Id && p.Email != null && p.Email.Equals(trimmedEmail, StringComparison.OrdinalIgnoreCase),
                    ct);
                if (taken)
                    return (Refusals.Conflict("That email address is already in use by another member."), null);
            }
        }
        var login = await users.FindByIdAsync(invite.Person.Id.ToString());
        string name;
        if (login is not null && SignInRules.HasChosenName(login))
            name = login.UserName!;
        else
        {
            if (SignInRules.NameProblem(cmd.Name) is { } nameProblem)
                return (Problem(StatusCodes.Status400BadRequest, nameProblem), null);
            name = SignInRules.Normalize(cmd.Name!);
            if (await users.FindByNameAsync(name) is not null)
                return (Problem(StatusCodes.Status409Conflict, SignInRules.NameTakenTitle), null);
        }

        if (SignInRules.PasswordProblem(cmd.Password, name) is { } passwordProblem)
            return (Problem(StatusCodes.Status400BadRequest, passwordProblem), null);

        return (WolverineContinue.NoProblems, new PasswordTarget(login, name));
    }

    /// <summary>
    /// Claims the invite (a version-checked write that commits first, so of two registrations racing on one invite the loser gets the
    /// invite's 403), then writes the login in one Identity write: the name, the password's hash, a new security stamp and a cleared
    /// lockout, all or nothing. A name another login took meanwhile is the 409, any other failure the titled 500; either way the claim
    /// is undone. Once Identity's write succeeds, the person's open chats are set to close when this request's answer is sent, even if
    /// what follows throws (old cookies stop working within the stamp interval; <see cref="SignIns.CloseChatsOnceSent"/> says why not
    /// before). Then the person is marked as having a login and signed in with a persistent cookie carrying amr "pwd", as the password
    /// sign-in issues: 204.
    /// </summary>
    // Idiom deviation: the answer is decided by writes that must happen in a fixed order, after the gates (the claim, whose lost race is
    // the 403; Identity's write, whose duplicate name is the 409 and whose failure is a titled 500), so it is an IResult (skill
    // wolverine-http-return-types, decision table, last row: a titled verdict only the write itself can reach). The method cannot be
    // pure: the claim must commit before Identity writes and be undone if Identity fails, so it is its own session saved here, and
    // the person is saved before the cookie is issued, rather than storage actions Wolverine would commit after the method returns.
    [AllowAnonymous]
    [EnableRateLimiting(PasswordRateLimit.Policy)]
    [WolverinePost("/api/auth/password/register")]
    public static async Task<(IResult, OutgoingMessages)> Post(CompletePasswordRegistration cmd, [NotBody] UsableInvite invite, [NotBody] PasswordTarget target,
        IDocumentStore store, IDocumentSession session, UserManager<MeshsteadUser> users, SignInManager<MeshsteadUser> signIn,
        ConnectionRegistry connections, PublicUrl publicUrl, HttpContext context, TimeProvider clock, CancellationToken ct)
    {
        var person = invite.Person;
        var now = clock.GetUtcNow();
        if (!await Invites.ClaimAsync(store, invite.Invite, now, ct))
            return (Results.Problem(Invites.InvalidInvite()), []);

        var user = target.Login ?? new MeshsteadUser { Id = person.Id, PersonId = person.Id };
        user.UserName = target.Name;
        user.PasswordHash = users.PasswordHasher.HashPassword(user, cmd.Password);
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        user.AccessFailedCount = 0;
        user.LockoutEnd = null;
        user.LockoutEnabled = true;

        bool written, duplicate = false;
        try
        {
            // One write: a new login is created with everything on it, an existing one updated (UserManager normalizes the name).
            var result = target.Login is null ? await users.CreateAsync(user) : await users.UpdateAsync(user);
            written = result.Succeeded;
            duplicate = result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.DuplicateUserName));
        }
        catch (DbUpdateException e) when (StoreRaces.IsLostRace(e))
        {
            // The unique name index refused it: another registration took the name after the check.
            written = false;
            duplicate = true;
        }
        catch
        {
            await Invites.UnclaimAsync(store, invite.Invite.Id);
            throw;
        }

        if (!written)
        {
            await Invites.UnclaimAsync(store, invite.Invite.Id);
            return (duplicate
                ? Results.Problem(statusCode: StatusCodes.Status409Conflict, title: SignInRules.NameTakenTitle)
                : Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: WriteFailedTitle), []);
        }

        // The new password is in place: old chats close whatever happens next.
        SignIns.CloseChatsOnceSent(context, connections, person.Id);

        var cascade = new OutgoingMessages();
        if (Person.IsValidTimeZone(cmd.TimeZone))
            person.TimeZone = cmd.TimeZone!;

        if (invite.Invite.SentToEmail is { } sentTo
            && string.Equals(sentTo, person.Email, StringComparison.OrdinalIgnoreCase))
        {
            person.EmailVerifiedAt ??= now;
            if (string.Equals(person.PendingEmail, person.Email, StringComparison.OrdinalIgnoreCase))
                person.PendingEmail = null;
        }

        if (!invite.Invite.IsRecovery && string.IsNullOrWhiteSpace(person.Email) && !string.IsNullOrWhiteSpace(cmd.Email))
        {
            var trimmedEmail = cmd.Email.Trim();
            var smtp = await session.LoadAsync<SystemEmailSetting>(person.OrgId, ct);
            if (smtp is { Enabled: true })
            {
                var org = await session.LoadAsync<Organization>(person.OrgId, ct);
                person.PendingEmail = trimmedEmail;
                var verifyToken = EmailVerificationToken.Issue(person.OrgId, person.Id, trimmedEmail, now);
                session.DeleteWhere<EmailVerificationToken>(t => t.PersonId == person.Id && t.Id != verifyToken.Id && t.UsedAt == null);
                session.Store(verifyToken);
                cascade.Add(EmailVerificationHelper.BuildVerificationEmail(person.OrgId, org?.Name, trimmedEmail, verifyToken.Id, publicUrl));
            }
            else
            {
                person.Email = trimmedEmail;
            }
        }

        person.HasLogin = true;
        session.Store(person);
        await session.SaveChangesAsync(ct);

        await SignIns.DeleteAllUserSessionsAsync(store, person.Id, ct);
        if (invite.Invite.IsRecovery)
            cascade.Add(new NotifySecurityEvent(person.OrgId, person.Id, SecurityAlertKind.RecoveryCompleted));

        var totp = await session.LoadAsync<UserTotp>(person.Id, ct);
        if (totp is { Enabled: true })
        {
            var dataProtection = context.RequestServices.GetRequiredService<IDataProtectionProvider>();
            TwoFactorChallengeCookie.Issue(
                context,
                dataProtection,
                user.PersonId,
                user.SecurityStamp ?? "",
                now,
                isRecoveryReset: invite.Invite.IsRecovery);
            return (Results.Ok(new PasswordSignInChallengeResponse()), cascade);
        }

        if (context.Request.Cookies.ContainsKey(TwoFactorChallengeCookie.CookieName))
            TwoFactorChallengeCookie.Clear(context);

        await SignIns.SignInNewSessionAsync(context, store, signIn, user, person.OrgId, "pwd", clock, persistent: true, ct);
        return (Results.NoContent(), cascade);
    }

    private static ProblemDetails Problem(int status, string title) => new() { Status = status, Title = title };
}
