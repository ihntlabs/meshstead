using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Meshstead.Identity;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public sealed record BeginPasskeyRegistration(string InviteCode);

public static class PasskeyRegisterOptionsEndpoint
{
    [AllowAnonymous]
    [WolverinePost("/api/auth/passkey/register/options")]
    public static async Task<IResult> Post(BeginPasskeyRegistration cmd, IQuerySession session,
        SignInManager<MeshsteadUser> signIn, TimeProvider clock, CancellationToken ct)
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
