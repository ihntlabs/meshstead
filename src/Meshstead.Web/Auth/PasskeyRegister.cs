using System.Security.Claims;
using System.Text.Json;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Identity;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public sealed record CompletePasskeyRegistration(string InviteCode, JsonElement Credential);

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
        SignInManager<MeshsteadUser> signIn)
    {
        var attestation = await signIn.PerformPasskeyAttestationAsync(cmd.Credential.GetRawText());
        if (!attestation.Succeeded)
            return (new ProblemDetails { Status = StatusCodes.Status400BadRequest, Title = UnverifiedTitle, Detail = attestation.Failure?.Message }, null);

        // The ceremony must be for the invited person, not for options obtained with another invite.
        if (attestation.UserEntity.Id != invite.Person.Id.ToString())
            return (Invites.InvalidInvite(), null);

        return (WolverineContinue.NoProblems, attestation.Passkey);
    }

    /// <summary>
    /// Creates the login if the person has none, stores the passkey, marks the invite used and the person as having a login, and
    /// signs them in: 204. A titled 500 if Identity cannot create the login or store the passkey, and then nothing of ours is written.
    /// </summary>
    // Idiom deviation: the answer is decided by Identity's own writes (the login, then the passkey: each a titled 500 when it fails),
    // after the gates, so it is an IResult (skill wolverine-http-return-types, decision table, last row: a titled verdict only the
    // write itself can reach). The method cannot be pure: Identity's writes are imperative calls (create the login, store the
    // passkey, sign in) in a fixed order, and its titled 500s are decided by them. The invite and the person stay session writes
    // beside those calls, in that order, rather than storage actions returned with Storage.Nothing<T>() on the 500 paths: moving only
    // ours out would hide the order without making the method pure.
    [AllowAnonymous]
    [WolverinePost("/api/auth/passkey/register")]
    public static async Task<IResult> Post(CompletePasskeyRegistration cmd, [NotBody] UsableInvite invite, [NotBody] UserPasskeyInfo passkey,
        IDocumentSession session, SignInManager<MeshsteadUser> signIn, UserManager<MeshsteadUser> users, TimeProvider clock)
    {
        var person = invite.Person;
        var user = await users.FindByIdAsync(person.Id.ToString());
        if (user is null)
        {
            user = new MeshsteadUser { Id = person.Id, PersonId = person.Id, UserName = person.Id.ToString("N") };
            var created = await users.CreateAsync(user);
            if (!created.Succeeded)
                return Results.Problem(statusCode: 500, title: "Could not create the login.");
        }

        var stored = await users.AddOrUpdatePasskeyAsync(user, passkey);
        if (!stored.Succeeded)
            return Results.Problem(statusCode: 500, title: "Could not store the passkey.");

        invite.Invite.UsedAt = clock.GetUtcNow();
        person.HasLogin = true;
        session.Store(invite.Invite);
        session.Store(person);

        // As every other sign-in does, and as Identity's passkey sign-in issues it: amr "pwd".
        await signIn.SignInWithClaimsAsync(user, SignIns.PropertiesNow(clock), [new Claim("amr", "pwd")]);
        return Results.NoContent();
    }
}
