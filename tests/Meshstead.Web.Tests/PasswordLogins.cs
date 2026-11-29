using Meshstead.Identity;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Identity;

namespace Meshstead.Web.Tests;

/// <summary>Test-only: makes a person's login with a chosen name and a password, through Identity, as the routes would.</summary>
public static class PasswordLogins
{
    /// <summary>
    /// Creates the login the passkey route would (its id and person are the person's id) with <paramref name="name"/> as its sign-in
    /// name, stored normalized, and <paramref name="password"/> hashed by Identity. Only the login: the person's own document is not touched.
    /// </summary>
    public static async Task CreateAsync(MeshsteadFixture f, Guid personId, string name, string password)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
        var created = await users.CreateAsync(new MeshsteadUser { Id = personId, PersonId = personId, UserName = SignInRules.Normalize(name) }, password);
        created.Succeeded.ShouldBeTrue(string.Join("; ", created.Errors.Select(e => e.Code)));
    }
}
