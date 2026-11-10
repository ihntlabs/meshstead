using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Wolverine.Http;

namespace Porchlight.Web.Auth;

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
