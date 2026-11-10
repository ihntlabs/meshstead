using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Wolverine.Http;

namespace Porchlight.Web.Auth;

public static class PasskeySignInOptionsEndpoint
{
    [AllowAnonymous]
    [WolverinePost("/api/auth/passkey/signin/options")]
    public static async Task<IResult> Post(SignInManager<PorchlightUser> signIn) =>
        Results.Content(await signIn.MakePasskeyRequestOptionsAsync(null), "application/json");
}
