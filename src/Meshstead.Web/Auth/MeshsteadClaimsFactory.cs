using Meshstead.Identity;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Meshstead.Web.Auth;

/// <summary>Puts the person claim on the cookie principal, so <c>GetPersonId()</c> works for real sign-ins.</summary>
public sealed class MeshsteadClaimsFactory(UserManager<MeshsteadUser> users, IOptions<IdentityOptions> options)
    : UserClaimsPrincipalFactory<MeshsteadUser>(users, options)
{
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(MeshsteadUser user)
    {
        var identity = await base.GenerateClaimsAsync(user);
        identity.AddClaim(new Claim(ClaimsPrincipalExtensions.PersonClaim, user.PersonId.ToString()));
        return identity;
    }
}
