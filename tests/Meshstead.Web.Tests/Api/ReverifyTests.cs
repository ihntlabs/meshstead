using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class ReverifyTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Password = "correct horse battery";

    private async Task<T> WithUsersAsync<T>(Func<UserManager<MeshsteadUser>, Task<T>> act)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        return await act(scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>());
    }

    private AuthenticationTicket Ticket(HttpResponse response)
    {
        var cookie = response.Headers.SetCookie.FirstOrDefault(c =>
            c is not null && c.StartsWith("meshstead.auth=", StringComparison.Ordinal)
            && !c.StartsWith("meshstead.auth=;", StringComparison.Ordinal)).ShouldNotBeNull("a sign-in cookie");
        var value = cookie["meshstead.auth=".Length..].Split(';')[0];
        var options = f.Host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
        return options.TicketDataFormat.Unprotect(value).ShouldNotBeNull("a cookie the app can read");
    }

    [Fact]
    public async Task passkey_reverify_options_require_passkey_and_local_auth()
    {
        var setup = await f.SetupOrgAsync();
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff", Password);

        // No passkeys -> 400
        var noPk = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.AsPerson(jeff.PersonId);
            s.Post.Url("/api/me/reverify/passkey/options");
            s.IgnoreStatusCode();
        });
        noPk.Context.Response.StatusCode.ShouldBe(400);
        using (var doc = JsonDocument.Parse(await noPk.ReadAsTextAsync()))
            doc.RootElement.GetProperty("title").GetString().ShouldBe(SignInRules.NoPasskeysTitle);

        // Add passkey -> 200
        await WithUsersAsync(async users =>
        {
            var login = (await users.FindByIdAsync(jeff.PersonId.ToString()))!;
            return (await users.AddOrUpdatePasskeyAsync(login, AuthCallerTests.FakePasskey())).Succeeded;
        });
        var ok = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.AsPerson(jeff.PersonId);
            s.Post.Url("/api/me/reverify/passkey/options");
            s.StatusCodeShouldBe(200);
        });
        using (var doc = JsonDocument.Parse(await ok.ReadAsTextAsync()))
            doc.RootElement.GetProperty("challenge").GetString().ShouldNotBeNullOrEmpty();

        // SsoOnly -> 403
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var orgId = (await session.LoadAsync<Person>(setup.PersonId))!.OrgId;
            session.Store(new OidcProviderConfig
            {
                OrgId = orgId,
                Enabled = true,
                SsoOnly = true,
                IssuerUrl = "https://idp.example.test",
                ClientId = "client",
            });
            await session.SaveChangesAsync();
        }
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.AsPerson(jeff.PersonId);
            s.Post.Url("/api/me/reverify/passkey/options");
            s.StatusCodeShouldBe(403);
        });
    }

    [Fact]
    public async Task passkey_reverify_refreshes_signed_in_at_keeping_sid_and_rejects_other_person()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        var gus = await f.AddPersonAsync(setup.PersonId, "Gus");

        await WithUsersAsync(async users =>
        {
            var u1 = new MeshsteadUser { Id = amanda.PersonId, PersonId = amanda.PersonId, UserName = amanda.PersonId.ToString("N") };
            (await users.CreateAsync(u1)).Succeeded.ShouldBeTrue();
            (await users.AddOrUpdatePasskeyAsync(u1, AuthCallerTests.FakePasskey())).Succeeded.ShouldBeTrue();

            var u2 = new MeshsteadUser { Id = gus.PersonId, PersonId = gus.PersonId, UserName = gus.PersonId.ToString("N") };
            (await users.CreateAsync(u2)).Succeeded.ShouldBeTrue();
            (await users.AddOrUpdatePasskeyAsync(u2, AuthCallerTests.FakePasskey())).Succeeded.ShouldBeTrue();
            return true;
        });

        await using var scope = f.Host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
        var amandaLogin = (await users.FindByIdAsync(amanda.PersonId.ToString()))!;
        var gusLogin = (await users.FindByIdAsync(gus.PersonId.ToString()))!;
        var sid = Guid.NewGuid();
        var orgId = (await scope.ServiceProvider.GetRequiredService<IQuerySession>().LoadAsync<Person>(amanda.PersonId))!.OrgId;
        var caller = new Person { Id = amanda.PersonId, OrgId = orgId, DisplayName = "Amanda" };
        var cmd = new CompletePasskeyReverify(JsonDocument.Parse("""{"id":"fake"}""").RootElement);

        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        var ctx = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var oldProps = new AuthenticationProperties(new Dictionary<string, string?>
        {
            [SignIns.SignedInAtItem] = f.Clock.GetUtcNow().AddMinutes(-30).ToString("O", CultureInfo.InvariantCulture),
        })
        { IsPersistent = false };
        ctx.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(TestAuthHandler.PersonClaim, amanda.PersonId.ToString()),
            new Claim(ClaimsPrincipalExtensions.SessionIdClaim, sid.ToString("D")),
            new Claim("amr", "passkey"),
        ], TestAuthHandler.SchemeName));
        ctx.Features.Set<IAuthenticateResultFeature>(new FakeAuthFeature(AuthenticateResult.Success(new AuthenticationTicket(ctx.User, oldProps, TestAuthHandler.SchemeName))));
        accessor.HttpContext = ctx;

        try
        {
            // Another person's passkey -> 403
            var wrongCeremony = new AuthCallerTests.FakeCeremony(scope.ServiceProvider, PasskeyAttestationResult.Fail(new PasskeyException("unused")))
            {
                Assertion = () => Task.FromResult(PasskeyAssertionResult.Success(AuthCallerTests.FakePasskey(), gusLogin)),
            };
            var wrongResult = await PasskeyReverifyEndpoint.Post(cmd, caller, wrongCeremony, ctx, f.Clock);
            using (var ms = new MemoryStream())
            {
                ctx.Response.Body = ms;
                await wrongResult.ExecuteAsync(ctx);
                ctx.Response.StatusCode.ShouldBe(403);
            }

            // Own passkey -> 204, refreshes SignedInAt, keeps sid & non-persistent
            var before = f.Clock.GetUtcNow();
            var okCeremony = new AuthCallerTests.FakeCeremony(scope.ServiceProvider, PasskeyAttestationResult.Fail(new PasskeyException("unused")))
            {
                Assertion = () => Task.FromResult(PasskeyAssertionResult.Success(AuthCallerTests.FakePasskey(), amandaLogin)),
            };
            var okResult = await PasskeyReverifyEndpoint.Post(cmd, caller, okCeremony, ctx, f.Clock);
            using (var ms = new MemoryStream())
            {
                ctx.Response.Body = ms;
                await okResult.ExecuteAsync(ctx);
                ctx.Response.StatusCode.ShouldBe(204);
            }
            var after = f.Clock.GetUtcNow();

            var ticket = Ticket(ctx.Response);
            ticket.Principal.GetSessionId().ShouldBe(sid);
            ticket.Principal.FindFirstValue("amr").ShouldBe("passkey");
            ticket.Properties.IsPersistent.ShouldBeFalse();
            var refreshedAt = DateTimeOffset.Parse(ticket.Properties.Items[SignIns.SignedInAtItem]!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            refreshedAt.ShouldBeInRange(before, after);
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    [Fact]
    public async Task password_reverify_refreshes_signed_in_at_counts_failures_and_respects_sso_only()
    {
        var setup = await f.SetupOrgAsync();
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff", Password);
        var now = f.Clock.GetUtcNow();

        // Wrong password -> 400 and increments AccessFailedCount
        var wrong = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.AsPerson(jeff.PersonId);
            s.Post.Json(new { password = "wrong-password-123" }).ToUrl("/api/me/reverify/password");
            s.IgnoreStatusCode();
        });
        wrong.Context.Response.StatusCode.ShouldBe(400);
        (await WithUsersAsync(async u => (await u.FindByIdAsync(jeff.PersonId.ToString()))!.AccessFailedCount)).ShouldBe(1);

        // Right password -> 204 and refreshes SignedInAt
        var before = f.Clock.GetUtcNow();
        var ok = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.AsPerson(jeff.PersonId);
            s.WithRequestHeader(TestAuthHandler.SignedInAtHeader, now.AddMinutes(-20).ToString("O", CultureInfo.InvariantCulture));
            s.Post.Json(new { password = Password }).ToUrl("/api/me/reverify/password");
            s.StatusCodeShouldBe(204);
        });
        var after = f.Clock.GetUtcNow();
        var ticket = Ticket(ok.Context.Response);
        var refreshedAt = DateTimeOffset.Parse(ticket.Properties.Items[SignIns.SignedInAtItem]!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        refreshedAt.ShouldBeInRange(before, after);
        (await WithUsersAsync(async u => (await u.FindByIdAsync(jeff.PersonId.ToString()))!.AccessFailedCount)).ShouldBe(0);

        // SsoOnly -> 403
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var orgId = (await session.LoadAsync<Person>(setup.PersonId))!.OrgId;
            session.Store(new OidcProviderConfig
            {
                OrgId = orgId,
                Enabled = true,
                SsoOnly = true,
                IssuerUrl = "https://idp.example.test",
                ClientId = "client",
            });
            await session.SaveChangesAsync();
        }
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.AsPerson(jeff.PersonId);
            s.Post.Json(new { password = Password }).ToUrl("/api/me/reverify/password");
            s.StatusCodeShouldBe(403);
        });
    }

    private sealed class FakeAuthFeature(AuthenticateResult result) : IAuthenticateResultFeature
    {
        public AuthenticateResult? AuthenticateResult { get; set; } = result;
    }
}
