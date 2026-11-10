using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Porchlight.Web.Auth;

/// <summary>Puts the person claim on the cookie principal, so <c>GetPersonId()</c> works for real sign-ins.</summary>
public sealed class PorchlightClaimsFactory(UserManager<PorchlightUser> users, IOptions<IdentityOptions> options)
    : UserClaimsPrincipalFactory<PorchlightUser>(users, options)
{
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(PorchlightUser user)
    {
        var identity = await base.GenerateClaimsAsync(user);
        identity.AddClaim(new Claim(ClaimsPrincipalExtensions.PersonClaim, user.PersonId.ToString()));
        return identity;
    }
}
