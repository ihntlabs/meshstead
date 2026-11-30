using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Meshstead.Identity;

namespace Meshstead.Web.Auth;

/// <summary>
/// Puts the person claim on the cookie principal, so <c>GetPersonId()</c> works for real sign-ins. The name claim carries the person
/// id ("N"), not the login's <c>UserName</c>: that is now the chosen sign-in name, and a <c>User.Identity.Name</c> must never quietly
/// stand in for how a person is addressed (their display name). Nothing reads the name claim; the id is what it held before sign-in
/// names existed.
/// </summary>
public sealed class MeshsteadClaimsFactory(UserManager<MeshsteadUser> users, IOptions<IdentityOptions> options)
    : UserClaimsPrincipalFactory<MeshsteadUser>(users, options)
{
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(MeshsteadUser user)
    {
        var identity = await base.GenerateClaimsAsync(user);
        foreach (var name in identity.FindAll(identity.NameClaimType).ToList())
            identity.RemoveClaim(name);
        identity.AddClaim(new Claim(identity.NameClaimType, user.PersonId.ToString("N")));
        identity.AddClaim(new Claim(ClaimsPrincipalExtensions.PersonClaim, user.PersonId.ToString()));
        return identity;
    }
}
