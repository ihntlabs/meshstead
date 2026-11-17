using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Meshstead.Identity;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public sealed record CompletePasskeySignIn(JsonElement Credential);

public static class PasskeySignInEndpoint
{
    /// <summary>
    /// The sign-in ceremony: 204 with the sign-in cookie for a credential Identity accepts, an empty 401 for any other (a rejected
    /// credential, or one that does not parse). The status is chosen by the ceremony itself, which is the act, so it is the method's
    /// <c>int</c> (skill wolverine-http-return-types, decision table: a status chosen after the write, with no body); the cookie is
    /// Identity's, set on the response by <see cref="SignInManager{TUser}.PasskeySignInAsync"/>. The route is anonymous: the
    /// credential, not a caller, says who is signing in.
    /// </summary>
    [AllowAnonymous]
    [WolverinePost("/api/auth/passkey/signin")]
    public static async Task<int> Post(CompletePasskeySignIn cmd, SignInManager<MeshsteadUser> signIn, ILogger<CompletePasskeySignIn> logger)
    {
        try
        {
            var result = await signIn.PasskeySignInAsync(cmd.Credential.GetRawText());
            return result.Succeeded ? StatusCodes.Status204NoContent : StatusCodes.Status401Unauthorized;
        }
        catch (Exception e) when (e is PasskeyException or JsonException or InvalidOperationException or FormatException)
        {
            logger.LogInformation(e, "Passkey sign-in rejected.");
            return StatusCodes.Status401Unauthorized;
        }
    }
}
