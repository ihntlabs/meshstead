using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Meshstead.Identity;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public sealed record CompletePasskeySignIn(JsonElement Credential);

public static class PasskeySignInEndpoint
{
    [AllowAnonymous]
    [WolverinePost("/api/auth/passkey/signin")]
    public static async Task<IResult> Post(CompletePasskeySignIn cmd, SignInManager<MeshsteadUser> signIn, ILogger<CompletePasskeySignIn> logger)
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
