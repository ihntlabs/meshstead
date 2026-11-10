using System.Security.Claims;
using System.Text.Json;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Porchlight.Circles;
using Wolverine.Http;

namespace Porchlight.Web.Auth;

public sealed record BeginPasskeyRegistration(string InviteCode);
public sealed record CompletePasskeyRegistration(string InviteCode, JsonElement Credential);
public sealed record CompletePasskeySignIn(JsonElement Credential);
public sealed record MeResponse(Guid PersonId, string DisplayName, CircleRole Role, string CircleName);

internal static class Invites
{
    /// <summary>The invite and its person, or null when the code is missing, used, expired or orphaned.</summary>
    public static async Task<(Invite Invite, Person Person)?> LoadUsableAsync(IQuerySession session, string? code, DateTimeOffset now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var invite = await session.LoadAsync<Invite>(code, ct);
        if (invite is null || !invite.IsUsableAt(now)) return null;
        var person = await session.LoadAsync<Person>(invite.PersonId, ct);
        return person is null ? null : (invite, person);
    }

    public static IResult InvalidInvite() =>
        Results.Problem(statusCode: 403, title: "This invite link isn't valid any more.");
}

public static class PasskeyRegisterOptionsEndpoint
{
    [AllowAnonymous]
    [WolverinePost("/api/auth/passkey/register/options")]
    public static async Task<IResult> Post(BeginPasskeyRegistration cmd, IQuerySession session,
        SignInManager<PorchlightUser> signIn, TimeProvider clock, CancellationToken ct)
    {
        if (await Invites.LoadUsableAsync(session, cmd.InviteCode, clock.GetUtcNow(), ct) is not { } found)
            return Invites.InvalidInvite();

        var json = await signIn.MakePasskeyCreationOptionsAsync(new PasskeyUserEntity
        {
            Id = found.Person.Id.ToString(),
            Name = found.Person.DisplayName,
            DisplayName = found.Person.DisplayName,
        });
        return Results.Content(json, "application/json");
    }
}

public static class PasskeyRegisterEndpoint
{
    [AllowAnonymous]
    [WolverinePost("/api/auth/passkey/register")]
    public static async Task<IResult> Post(CompletePasskeyRegistration cmd, IDocumentSession session,
        SignInManager<PorchlightUser> signIn, UserManager<PorchlightUser> users, TimeProvider clock, CancellationToken ct)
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
            user = new PorchlightUser { Id = person.Id, PersonId = person.Id, UserName = person.Id.ToString("N") };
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

public static class PasskeySignInOptionsEndpoint
{
    [AllowAnonymous]
    [WolverinePost("/api/auth/passkey/signin/options")]
    public static async Task<IResult> Post(SignInManager<PorchlightUser> signIn) =>
        Results.Content(await signIn.MakePasskeyRequestOptionsAsync(null), "application/json");
}

public static class PasskeySignInEndpoint
{
    [AllowAnonymous]
    [WolverinePost("/api/auth/passkey/signin")]
    public static async Task<IResult> Post(CompletePasskeySignIn cmd, SignInManager<PorchlightUser> signIn, ILogger<CompletePasskeySignIn> logger)
    {
        try
        {
            var result = await signIn.PasskeySignInAsync(cmd.Credential.GetRawText());
            return result.Succeeded ? Results.NoContent() : Results.Unauthorized();
        }
        catch (Exception e) when (e is PasskeyException or JsonException or InvalidOperationException or FormatException)
        {
            logger.LogInformation(e, "Passkey sign-in rejected.");
            return Results.Unauthorized();
        }
    }
}

public static class SignOutEndpoint
{
    [AllowAnonymous]
    [WolverinePost("/api/auth/signout")]
    public static async Task<IResult> Post(SignInManager<PorchlightUser> signIn)
    {
        await signIn.SignOutAsync();
        return Results.NoContent();
    }
}

public static class MeEndpoint
{
    [WolverineGet("/api/me")]
    public static async Task<MeResponse> Get(ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var person = await session.LoadCallerAsync(user, ct);
        var circle = await session.LoadAsync<Circle>(person.CircleId, ct);
        return new MeResponse(person.Id, person.DisplayName, person.Role, circle?.Name ?? "");
    }
}
