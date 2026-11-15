using System.Security.Claims;
using System.Text.Encodings.Web;
using Alba;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshstead.Web.Tests;

/// <summary>
/// Test-only authentication: header <c>X-Test-Person: &lt;guid&gt;</c> becomes a principal with
/// claim <c>meshstead:person</c> and the name the app's sign-ins carry (the id, "N"). Registered only inside <see cref="MeshsteadFixture"/>.
/// </summary>
public sealed class TestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";
    public const string HeaderName = "X-Test-Person";
    public const string PersonClaim = "meshstead:person";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(HeaderName, out var values))
            return Task.FromResult(AuthenticateResult.NoResult());

        if (!Guid.TryParse(values.ToString(), out var personId))
            return Task.FromResult(AuthenticateResult.Fail("bad test person header"));

        // The name is the person's id ("N"), as the app's own sign-in names are (PasskeyRegister).
        var identity = new ClaimsIdentity([new Claim(PersonClaim, personId.ToString()), new Claim(ClaimTypes.Name, personId.ToString("N"))], SchemeName);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}

public static class ScenarioExtensions
{
    public static Scenario AsPerson(this Scenario s, Guid personId)
    {
        s.WithRequestHeader(TestAuthHandler.HeaderName, personId.ToString());
        return s;
    }
}
