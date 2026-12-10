using System.Security.Claims;
using System.Text.Json;
using Marten;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class MySessionsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Password = "correct horse battery";

    private IDocumentStore Store => f.Host.Services.GetRequiredService<IDocumentStore>();

    private async Task<string> SignInForCookieAsync(Guid personId, string userAgent = "Mozilla/5.0 Firefox/122.0")
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var users = sp.GetRequiredService<UserManager<MeshsteadUser>>();
        var signIn = sp.GetRequiredService<SignInManager<MeshsteadUser>>();
        var accessor = sp.GetRequiredService<IHttpContextAccessor>();

        var login = (await users.FindByIdAsync(personId.ToString()))!;
        Guid orgId;
        await using (var q = Store.QuerySession())
            orgId = (await q.LoadAsync<Person>(personId))!.OrgId;

        var httpContext = new DefaultHttpContext { RequestServices = sp };
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("localhost");
        httpContext.Request.Headers.UserAgent = userAgent;
        accessor.HttpContext = httpContext;
        try
        {
            await SignIns.SignInNewSessionAsync(httpContext, Store, signIn, login, orgId, "pwd", f.Clock, persistent: true);
            var setCookie = httpContext.Response.Headers.SetCookie
                .First(c => c is not null && c.StartsWith("meshstead.auth=", StringComparison.Ordinal)
                    && !c.StartsWith("meshstead.auth=;", StringComparison.Ordinal))!;
            return setCookie.Split(';')[0];
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private static string ExtractAuthCookiePair(IScenarioResult r)
    {
        var setCookie = r.Context.Response.Headers.SetCookie
            .FirstOrDefault(c => c is not null && c.StartsWith("meshstead.auth=", StringComparison.Ordinal)
                && !c.StartsWith("meshstead.auth=;", StringComparison.Ordinal))
            .ShouldNotBeNull("a sign-in cookie");
        return setCookie.Split(';')[0];
    }

    private AuthenticationTicket UnprotectCookie(string cookiePair)
    {
        var value = cookiePair["meshstead.auth=".Length..];
        var options = f.Host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(IdentityConstants.ApplicationScheme);
        return options.TicketDataFormat.Unprotect(value).ShouldNotBeNull("valid auth ticket");
    }

    private Task<IScenarioResult> GetWithCookieAsync(string url, string cookiePair) =>
        f.Host.Scenario(s =>
        {
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", cookiePair);
            s.Get.Url(url);
            s.IgnoreStatusCode();
        });

    private Task<IScenarioResult> DeleteWithCookieAsync(string url, string cookiePair) =>
        f.Host.Scenario(s =>
        {
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", cookiePair);
            s.Delete.Url(url);
            s.IgnoreStatusCode();
        });

    private Task<IScenarioResult> PostWithCookieAsync(string url, object body, string cookiePair) =>
        f.Host.Scenario(s =>
        {
            s.WithRequestHeader(TestAuthHandler.UseCookieHeader, "1");
            s.WithRequestHeader("Cookie", cookiePair);
            s.Post.Json(body).ToUrl(url);
            s.IgnoreStatusCode();
        });

    private static async Task<string?> TitleAsync(IScenarioResult r)
    {
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.GetProperty("title").GetString();
    }

    [Fact]
    public async Task list_sessions_returns_caller_sessions_ordered_with_current_first()
    {
        var jeff = await f.SetupOrgAsync();
        var bob = await f.AddPersonAsync(jeff.PersonId, "Bob");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", Password);
        await PasswordLogins.CreateAsync(f, bob.PersonId, "bob.b", Password);

        var cookie1 = await SignInForCookieAsync(jeff.PersonId, "Mozilla/5.0 (X11; Linux x86_64) Firefox/122.0");
        f.Clock.Advance(TimeSpan.FromSeconds(10));
        var cookie2 = await SignInForCookieAsync(jeff.PersonId, "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) Chrome/121.0.0.0 Safari/537.36");
        _ = await SignInForCookieAsync(bob.PersonId);

        var r = await GetWithCookieAsync("/api/me/sessions", cookie1);
        r.Context.Response.StatusCode.ShouldBe(200);
        var sessions = (await r.ReadAsJsonAsync<List<MySessionSummary>>()).ShouldNotBeNull();
        sessions.Count.ShouldBe(2);
        sessions[0].IsCurrent.ShouldBeTrue();
        sessions[0].DeviceLabel.ShouldBe("Firefox on Linux");
        sessions[0].SignInMethod.ShouldBe("pwd");
        sessions[1].IsCurrent.ShouldBeFalse();
        sessions[1].DeviceLabel.ShouldBe("Chrome on macOS");

        var sid2 = Guid.Parse(UnprotectCookie(cookie2).Principal.FindFirstValue(ClaimsPrincipalExtensions.SessionIdClaim)!);
        sessions[1].Id.ShouldBe(sid2);
    }

    [Fact]
    public async Task revoke_session_401s_target_409s_current_and_403s_when_stale()
    {
        var jeff = await f.SetupOrgAsync();
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", Password);

        var cookie1 = await SignInForCookieAsync(jeff.PersonId);
        var cookie2 = await SignInForCookieAsync(jeff.PersonId);
        var sid1 = Guid.Parse(UnprotectCookie(cookie1).Principal.FindFirstValue(ClaimsPrincipalExtensions.SessionIdClaim)!);
        var sid2 = Guid.Parse(UnprotectCookie(cookie2).Principal.FindFirstValue(ClaimsPrincipalExtensions.SessionIdClaim)!);

        // Revoking current session -> 409
        var selfRevoke = await DeleteWithCookieAsync($"/api/me/sessions/{sid1}", cookie1);
        selfRevoke.Context.Response.StatusCode.ShouldBe(409);
        (await TitleAsync(selfRevoke)).ShouldBe(SignInRules.CannotRevokeCurrentSessionTitle);

        // Revoking other session -> 204, then target cookie gets 401
        var revokeOther = await DeleteWithCookieAsync($"/api/me/sessions/{sid2}", cookie1);
        revokeOther.Context.Response.StatusCode.ShouldBe(204);

        var afterRevoke = await GetWithCookieAsync("/api/me/sessions", cookie2);
        afterRevoke.Context.Response.StatusCode.ShouldBe(401);

        // Current cookie still works
        var stillGood = await GetWithCookieAsync("/api/me/sessions", cookie1);
        stillGood.Context.Response.StatusCode.ShouldBe(200);

        // After > 10 min, SignedInRecently is false -> 403
        f.Clock.Advance(SignIns.RecentWindow + TimeSpan.FromSeconds(1));
        var staleRevoke = await DeleteWithCookieAsync($"/api/me/sessions/{sid1}", cookie1);
        staleRevoke.Context.Response.StatusCode.ShouldBe(403);
        (await TitleAsync(staleRevoke)).ShouldBe(SignInRules.NotRecentReverifyTitle);
    }

    [Fact]
    public async Task sign_out_others_revokes_other_sessions_and_pre_upgrade_cookies_but_keeps_current()
    {
        var jeff = await f.SetupOrgAsync();
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", Password);

        var currentCookie = await SignInForCookieAsync(jeff.PersonId);
        var otherCookie = await SignInForCookieAsync(jeff.PersonId);

        // Craft a pre-upgrade cookie (no meshstead:sid claim)
        string preUpgradeCookie;
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
            var factory = scope.ServiceProvider.GetRequiredService<IUserClaimsPrincipalFactory<MeshsteadUser>>();
            var login = (await users.FindByIdAsync(jeff.PersonId.ToString()))!;
            var principal = await factory.CreateAsync(login);
            var options = f.Host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(IdentityConstants.ApplicationScheme);
            var ticket = new AuthenticationTicket(principal, SignIns.PropertiesNow(f.Clock), IdentityConstants.ApplicationScheme);
            preUpgradeCookie = "meshstead.auth=" + options.TicketDataFormat.Protect(ticket);
        }

        // Stale sign-in -> 403
        f.Clock.Advance(SignIns.RecentWindow + TimeSpan.FromMinutes(1));
        var stale = await PostWithCookieAsync("/api/me/sessions/sign-out-others", new { }, currentCookie);
        stale.Context.Response.StatusCode.ShouldBe(403);

        // Fresh sign-in -> 200 with RevokedCount = 2 (currentCookie + otherCookie)
        var freshCookie = await SignInForCookieAsync(jeff.PersonId);
        var res = await PostWithCookieAsync("/api/me/sessions/sign-out-others", new { }, freshCookie);
        res.Context.Response.StatusCode.ShouldBe(200);
        var result = (await res.ReadAsJsonAsync<SignOutOthersResult>()).ShouldNotBeNull();
        result.RevokedCount.ShouldBe(2);

        var refreshedCookie = ExtractAuthCookiePair(res);
        (await GetWithCookieAsync("/api/me/sessions", refreshedCookie)).Context.Response.StatusCode.ShouldBe(200);
        (await GetWithCookieAsync("/api/me/sessions", otherCookie)).Context.Response.StatusCode.ShouldBe(401);

        // After security stamp validation interval (> 1 min), pre-upgrade cookie is also rejected
        f.Clock.Advance(TimeSpan.FromMinutes(2));
        (await GetWithCookieAsync("/api/me/sessions", preUpgradeCookie)).Context.Response.StatusCode.ShouldBe(401);
    }

    [Fact]
    public async Task security_stamp_validator_preserves_sid_and_amr_and_revoked_sid_still_401s()
    {
        var jeff = await f.SetupOrgAsync();
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", Password);

        var cookieA = await SignInForCookieAsync(jeff.PersonId);
        var cookieB = await SignInForCookieAsync(jeff.PersonId);
        var sidA = Guid.Parse(UnprotectCookie(cookieA).Principal.FindFirstValue(ClaimsPrincipalExtensions.SessionIdClaim)!);
        var sidB = Guid.Parse(UnprotectCookie(cookieB).Principal.FindFirstValue(ClaimsPrincipalExtensions.SessionIdClaim)!);

        // Revoke session B
        (await DeleteWithCookieAsync($"/api/me/sessions/{sidB}", cookieA)).Context.Response.StatusCode.ShouldBe(204);

        // Advance past SecurityStampValidatorOptions.ValidationInterval (1 minute)
        f.Clock.Advance(TimeSpan.FromMinutes(2));

        // Cookie A refreshes principal and keeps sid & amr
        var resA = await GetWithCookieAsync("/api/me/sessions", cookieA);
        resA.Context.Response.StatusCode.ShouldBe(200);
        var refreshedPair = resA.Context.Response.Headers.SetCookie
            .FirstOrDefault(c => c is not null && c.StartsWith("meshstead.auth=", StringComparison.Ordinal)
                && !c.StartsWith("meshstead.auth=;", StringComparison.Ordinal));
        if (refreshedPair is not null)
        {
            var ticket = UnprotectCookie(refreshedPair.Split(';')[0]);
            ticket.Principal.GetSessionId().ShouldBe(sidA);
            ticket.Principal.FindFirstValue("amr").ShouldBe("pwd");
        }

        // Revoked cookie B still 401s even after stamp validation interval
        (await GetWithCookieAsync("/api/me/sessions", cookieB)).Context.Response.StatusCode.ShouldBe(401);
    }

    [Fact]
    public async Task sliding_touch_updates_last_seen_and_expires_after_touch_interval()
    {
        var jeff = await f.SetupOrgAsync();
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", Password);

        var cookie = await SignInForCookieAsync(jeff.PersonId);
        var sid = Guid.Parse(UnprotectCookie(cookie).Principal.FindFirstValue(ClaimsPrincipalExtensions.SessionIdClaim)!);

        UserSession before;
        await using (var q = Store.QuerySession())
            before = (await q.LoadAsync<UserSession>(sid)).ShouldNotBeNull();

        f.Clock.Advance(SignIns.SessionTouchInterval + TimeSpan.FromMinutes(1));
        (await GetWithCookieAsync("/api/me/sessions", cookie)).Context.Response.StatusCode.ShouldBe(200);

        await using (var q = Store.QuerySession())
        {
            var after = (await q.LoadAsync<UserSession>(sid)).ShouldNotBeNull();
            after.LastSeenAt.ShouldBeGreaterThan(before.LastSeenAt + SignIns.SessionTouchInterval);
            after.ExpiresAt.ShouldBeGreaterThan(before.ExpiresAt + SignIns.SessionTouchInterval);
        }
    }

    [Fact]
    public async Task signout_and_deactivate_person_delete_sessions_and_sweep_deletes_expired_only()
    {
        var jeff = await f.SetupOrgAsync();
        var bob = await f.AddPersonAsync(jeff.PersonId, "Bob");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", Password);
        await PasswordLogins.CreateAsync(f, bob.PersonId, "bob.b", Password);

        var jeffCookie = await SignInForCookieAsync(jeff.PersonId);
        var jeffSid = Guid.Parse(UnprotectCookie(jeffCookie).Principal.FindFirstValue(ClaimsPrincipalExtensions.SessionIdClaim)!);
        var bobCookie = await SignInForCookieAsync(bob.PersonId);
        var bobSid = Guid.Parse(UnprotectCookie(bobCookie).Principal.FindFirstValue(ClaimsPrincipalExtensions.SessionIdClaim)!);

        // SignOut deletes jeff's session
        var signOut = await PostWithCookieAsync("/api/auth/signout", new { }, jeffCookie);
        signOut.Context.Response.StatusCode.ShouldBe(204);
        await using (var q = Store.QuerySession())
            (await q.LoadAsync<UserSession>(jeffSid)).ShouldBeNull();

        // DeactivatePerson deletes bob's sessions
        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff.PersonId);
            s.Post.Json(new { }).ToUrl($"/api/admin/people/{bob.PersonId}/deactivate");
            s.StatusCodeShouldBe(204);
        });
        await using (var q = Store.QuerySession())
            (await q.LoadAsync<UserSession>(bobSid)).ShouldBeNull();

        // SweepExpiredUserSessionsHandler deletes expired only
        Guid orgId;
        await using (var q = Store.QuerySession())
            orgId = (await q.LoadAsync<Person>(jeff.PersonId))!.OrgId;

        var now = f.Clock.GetUtcNow();
        var expiredId = Guid.NewGuid();
        var activeId = Guid.NewGuid();
        await using (var w = Store.LightweightSession())
        {
            w.Insert(new UserSession
            {
                Id = expiredId,
                OrgId = orgId,
                PersonId = jeff.PersonId,
                CreatedAt = now - TimeSpan.FromDays(31),
                LastSeenAt = now - TimeSpan.FromDays(31),
                ExpiresAt = now - TimeSpan.FromMinutes(1),
            });
            w.Insert(new UserSession
            {
                Id = activeId,
                OrgId = orgId,
                PersonId = jeff.PersonId,
                CreatedAt = now,
                LastSeenAt = now,
                ExpiresAt = now + TimeSpan.FromDays(10),
            });
            await w.SaveChangesAsync();
        }

        await f.Host.TrackActivity().SendMessageAndWaitAsync(new SweepExpiredUserSessions(now));

        await using (var q = Store.QuerySession())
        {
            (await q.LoadAsync<UserSession>(expiredId)).ShouldBeNull();
            (await q.LoadAsync<UserSession>(activeId)).ShouldNotBeNull();
        }
    }
}
