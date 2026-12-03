using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Meshstead.Identity;
using Meshstead.Web.Preview;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public static class SignOutEndpoint
{
    /// <summary>
    /// Clears the sign-in cookie: always an empty 204, signed in or not (a method with no answer; skill wolverine-http-return-types,
    /// decision table: a fixed success with no body, <c>void</c>). Anonymous, so a session whose person is gone can still sign out.
    /// </summary>
    [AllowAnonymous]
    [WolverinePost("/api/auth/signout")]
    public static async Task Post(SignInManager<MeshsteadUser> signIn, PreviewSessionStore previews)
    {
        if (signIn.Context.User.GetPersonId() is { } person)
            previews.RevokeForPerson(person.Value);
        await signIn.SignOutAsync();
    }
}
