using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Meshstead.Identity;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public static class PasskeySignInOptionsEndpoint
{
    [AllowAnonymous]
    [WolverinePost("/api/auth/passkey/signin/options")]
    public static async Task<IResult> Post(SignInManager<MeshsteadUser> signIn) =>
        Results.Content(await signIn.MakePasskeyRequestOptionsAsync(null), "application/json");
}
