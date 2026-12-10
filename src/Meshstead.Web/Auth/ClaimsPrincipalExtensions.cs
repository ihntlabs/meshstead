using System.Security.Claims;

namespace Meshstead.Web.Auth;

public static class ClaimsPrincipalExtensions
{
    public const string PersonClaim = "meshstead:person";
    public const string SessionIdClaim = "meshstead:sid";

    /// <summary>The authenticated person, or null. The only source of "who is acting".</summary>
    public static PersonId? GetPersonId(this ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true
        && Guid.TryParse(user.FindFirstValue(PersonClaim), out var id)
            ? new PersonId(id)
            : null;

    /// <summary>The live browser session id carried in the cookie, or null for pre-upgrade cookies and API keys.</summary>
    public static Guid? GetSessionId(this ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true
        && Guid.TryParse(user.FindFirstValue(SessionIdClaim), out var sid)
            ? sid
            : null;
}
