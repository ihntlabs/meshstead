namespace Meshstead.Web.Auth;

/// <summary>
/// Whether this request may use the password routes. Always yes today; it is the one place a later single sign-on switch turns them
/// off, and every password route asks it first (a 404 when it says no).
/// </summary>
public static class PasswordsAllowed
{
    public static bool For(HttpContext context) => true;
}
