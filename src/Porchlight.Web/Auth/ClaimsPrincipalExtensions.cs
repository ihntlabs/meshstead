using System.Security.Claims;

namespace Porchlight.Web.Auth;

public static class ClaimsPrincipalExtensions
{
    public const string PersonClaim = "porchlight:person";

    /// <summary>The authenticated person, or null. The only source of "who is acting".</summary>
    public static PersonId? GetPersonId(this ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true
        && Guid.TryParse(user.FindFirstValue(PersonClaim), out var id)
            ? new PersonId(id)
            : null;
}
