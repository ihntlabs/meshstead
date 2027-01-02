using System.Text.Json;
using Marten;
using Meshstead.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Core.SystemMail;
using Meshstead.Identity;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public sealed record CompletePasskeyRegistration(string InviteCode, JsonElement Credential, string? TimeZone = null, string? Email = null);

public static class PasskeyRegisterEndpoint
{
    /// <summary>The title of the 400 for a credential the ceremony does not verify (Identity's reason goes in its detail).</summary>
    public const string UnverifiedTitle = "The passkey could not be verified.";

    /// <summary>
    /// The invite the code names, if it can still be used; otherwise the 403 <see cref="Invites.InvalidInvite"/>, before any
    /// ceremony. The route is anonymous: the invite code, not a caller, says who is registering.
    /// </summary>
    public static Task<(ProblemDetails, UsableInvite?)> LoadAsync(CompletePasskeyRegistration cmd, IQuerySession session, TimeProvider clock, CancellationToken ct) =>
        Invites.GateAsync(session, cmd.InviteCode, clock.GetUtcNow(), ct);

    /// <summary>
    /// The ceremony's verdict, before anything is written: a credential Identity does not verify is a 400 with its reason, and one
    /// made for another person (options obtained with another invite) is the invite's 403. Otherwise a continue, with the verified
    /// passkey handed to the method.
    /// </summary>
    public static async Task<(ProblemDetails, UserPasskeyInfo?)> ValidateAsync(CompletePasskeyRegistration cmd, [NotBody] UsableInvite invite,
        SignInManager<MeshsteadUser> signIn, IQuerySession session, CancellationToken ct)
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
                var taken = await session.Query<Person>()
                    .AnyAsync(p => p.OrgId == invite.Person.OrgId && p.Id != invite.Person.Id && p.Email != null && p.Email.Equals(trimmedEmail, StringComparison.OrdinalIgnoreCase), ct);
                if (taken)
                    return (Refusals.Conflict("That email address is already in use by another member."), null);
            }
        }

        var totp = await session.LoadAsync<UserTotp>(invite.Person.Id, ct);
        if (totp is { Enabled: true })
            return (SignIns.Problem(StatusCodes.Status403Forbidden, SignInRules.InviteRequiresTotpPasswordResetTitle), null);

        var attestation = await signIn.PerformPasskeyAttestationAsync(cmd.Credential.GetRawText());
        if (!attestation.Succeeded)
            return (new ProblemDetails { Status = StatusCodes.Status400BadRequest, Title = UnverifiedTitle, Detail = attestation.Failure?.Message }, null);

        // The ceremony must be for the invited person, not for options obtained with another invite.
        if (attestation.UserEntity.Id != invite.Person.Id.ToString())
            return (Invites.InvalidInvite(), null);

        return (WolverineContinue.NoProblems, attestation.Passkey);
    }

    /// <summary>
    /// Claims the invite (a write that commits first, so of two registrations racing on one invite the loser gets the invite's 403 and
    /// writes nothing), then creates the login if the person has none and stores the passkey. A titled 500 if Identity cannot create the
    /// login or store the passkey, and the claim is undone (as it is when either throws), so the link can be used again. Then the person
    /// is marked as having a login and signed in: 204.
    /// </summary>
    // Idiom deviation: the answer is decided by writes that must happen in a fixed order, after the gates (the claim, whose lost race is
    // the 403; the login, then the passkey: each a titled 500 when it fails), so it is an IResult (skill wolverine-http-return-types,
    // decision table, last row: a titled verdict only the write itself can reach). The method cannot be pure: the claim must commit
    // before Identity writes and be undone if Identity fails, so it is its own session saved here, and the person is saved before the
    // cookie is issued, rather than storage actions Wolverine would commit after the method returns (as PasswordRegisterEndpoint.Post).
    // A failed passkey store gives the link back even if Identity kept the credential: the ceremony verified it for the invited
    // person, so it is their own passkey, and a link left used would strand a first admin on an ordinary failure.
    [AllowAnonymous]
    [WolverinePost("/api/auth/passkey/register")]
    public static async Task<(IResult, OutgoingMessages)> Post(CompletePasskeyRegistration cmd, [NotBody] UsableInvite invite, [NotBody] UserPasskeyInfo passkey,
        IDocumentStore store, IDocumentSession session, SignInManager<MeshsteadUser> signIn, UserManager<MeshsteadUser> users,
        ConnectionRegistry connections, PublicUrl publicUrl, HttpContext context, TimeProvider clock, CancellationToken ct)
    {
        var person = invite.Person;
        var now = clock.GetUtcNow();
        if (!await Invites.ClaimAsync(store, invite.Invite, now, ct))
            return (Results.Problem(Invites.InvalidInvite()), []);

        MeshsteadUser? user;
        string? failed = null;
        try
        {
            user = await users.FindByIdAsync(person.Id.ToString());
            var existed = user is not null;
            if (user is null)
            {
                user = new MeshsteadUser { Id = person.Id, PersonId = person.Id, UserName = person.Id.ToString("N") };
                if (!(await users.CreateAsync(user)).Succeeded)
                    failed = "Could not create the login.";
            }

            if (failed is null)
            {
                if (existed || invite.Invite.IsRecovery)
                    user.SecurityStamp = Guid.NewGuid().ToString("N");
                if (!(await users.AddOrUpdatePasskeyAsync(user, passkey)).Succeeded)
                    failed = "Could not store the passkey.";
            }
        }
        catch
        {
            await Invites.UnclaimAsync(store, invite.Invite.Id);
            throw;
        }

        if (failed is not null)
        {
            await Invites.UnclaimAsync(store, invite.Invite.Id);
            return (Results.Problem(statusCode: 500, title: failed), []);
        }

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
        SignIns.CloseChatsOnceSent(context, connections, person.Id);
        await SignIns.SignInNewSessionAsync(context, store, signIn, user, person.OrgId, "passkey", clock, persistent: false, ct);
        if (invite.Invite.IsRecovery)
            cascade.Add(new NotifySecurityEvent(person.OrgId, person.Id, SecurityAlertKind.RecoveryCompleted));
        return (Results.NoContent(), cascade);
    }
}
