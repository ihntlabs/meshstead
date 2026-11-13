using Meshstead.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public static class SignOutEndpoint
{
    [AllowAnonymous]
    [WolverinePost("/api/auth/signout")]
    public static async Task<IResult> Post(SignInManager<MeshsteadUser> signIn)
    {
        await signIn.SignOutAsync();
        return Results.NoContent();
    }
}
