using Meshstead.Identity;
using System.Text.Json;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public sealed record CompletePasskeyRegistration(string InviteCode, JsonElement Credential);

public static class PasskeyRegisterEndpoint
{
    [AllowAnonymous]
    [WolverinePost("/api/auth/passkey/register")]
    public static async Task<IResult> Post(CompletePasskeyRegistration cmd, IDocumentSession session,
        SignInManager<MeshsteadUser> signIn, UserManager<MeshsteadUser> users, TimeProvider clock, CancellationToken ct)
    {
        if (await Invites.LoadUsableAsync(session, cmd.InviteCode, clock.GetUtcNow(), ct) is not { } found)
            return Invites.InvalidInvite();
        var (invite, person) = found;

        var attestation = await signIn.PerformPasskeyAttestationAsync(cmd.Credential.GetRawText());
        if (!attestation.Succeeded)
            return Results.Problem(statusCode: 400, title: "The passkey could not be verified.", detail: attestation.Failure?.Message);

        // The ceremony must be for the invited person, not for options obtained with another invite.
        if (attestation.UserEntity.Id != person.Id.ToString())
            return Invites.InvalidInvite();

        var user = await users.FindByIdAsync(person.Id.ToString());
        if (user is null)
        {
            user = new MeshsteadUser { Id = person.Id, PersonId = person.Id, UserName = person.Id.ToString("N") };
            var created = await users.CreateAsync(user);
            if (!created.Succeeded)
                return Results.Problem(statusCode: 500, title: "Could not create the login.");
        }

        var stored = await users.AddOrUpdatePasskeyAsync(user, attestation.Passkey);
        if (!stored.Succeeded)
            return Results.Problem(statusCode: 500, title: "Could not store the passkey.");

        invite.UsedAt = clock.GetUtcNow();
        person.HasLogin = true;
        session.Store(invite);
        session.Store(person);

        await signIn.SignInAsync(user, isPersistent: true);
        return Results.NoContent();
    }
}
