using System.Security.Claims;

namespace Meshstead.Web.Auth;

public static class ClaimsPrincipalExtensions
{
    public const string PersonClaim = "meshstead:person";

    /// <summary>The authenticated person, or null. The only source of "who is acting".</summary>
    public static PersonId? GetPersonId(this ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true
        && Guid.TryParse(user.FindFirstValue(PersonClaim), out var id)
            ? new PersonId(id)
            : null;
}
