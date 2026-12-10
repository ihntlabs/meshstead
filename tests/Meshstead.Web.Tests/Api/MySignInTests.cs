using System.Globalization;
using System.Text.Json;
using Meshstead.Identity;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// Settings → Sign-in: <c>GET /api/me/sign-in</c> says how the caller signs in; <c>POST /api/me/password</c> changes the password
/// (the current one required), <c>POST /api/me/sign-in-name</c> renames the sign-in (the password required), and
/// <c>POST /api/me/password/new</c> adds a name and password to a passkey-only login, only within ten minutes of signing in.
/// </summary>
[Collection("meshstead")]
public class MySignInTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string PasswordA = "correct horse battery";
    private const string PasswordB = "another long passphrase";

    private Task<IScenarioResult> PostAsync(Guid person, string url, object body, DateTimeOffset? signedInAt = null) =>
        f.Host.Scenario(s =>
        {
            var from = TestAddresses.Next();
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = from);
            s.AsPerson(person);
            if (signedInAt is { } at)
                s.WithRequestHeader(TestAuthHandler.SignedInAtHeader, at.ToString("O", CultureInfo.InvariantCulture));
            s.Post.Json(body).ToUrl(url);
            s.IgnoreStatusCode();
        });

    private Task<IScenarioResult> SignInAsync(string name, string password) =>
        f.Host.Scenario(s =>
        {
            var from = TestAddresses.Next();
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = from);
            s.Post.Json(new { name, password }).ToUrl("/api/auth/password/signin");
            s.IgnoreStatusCode();
        });

    private async Task<MySignInInfo> InfoAsync(Guid person, DateTimeOffset? signedInAt = null)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            if (signedInAt is { } at)
                s.WithRequestHeader(TestAuthHandler.SignedInAtHeader, at.ToString("O", CultureInfo.InvariantCulture));
            s.Get.Url("/api/me/sign-in");
            s.StatusCodeShouldBe(200);
        });
        return (await r.ReadAsJsonAsync<MySignInInfo>()).ShouldNotBeNull();
    }

    private static int Status(IScenarioResult r) => r.Context.Response.StatusCode;

    private static async Task<string?> TitleAsync(IScenarioResult r)
    {
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.GetProperty("title").GetString();
    }

    /// <summary>The sign-in cookie the response set, opened: its claims and its properties.</summary>
    private AuthenticationTicket Ticket(IScenarioResult r)
    {
        var cookie = r.Context.Response.Headers.SetCookie.FirstOrDefault(c => c is not null && c.StartsWith("meshstead.auth=", StringComparison.Ordinal)
            && !c.StartsWith("meshstead.auth=;", StringComparison.Ordinal)).ShouldNotBeNull("a sign-in cookie");
        var value = cookie["meshstead.auth=".Length..].Split(';')[0];
        var options = f.Host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
        return options.TicketDataFormat.Unprotect(value).ShouldNotBeNull("a cookie the app can read");
    }

    private async Task<T> WithUsersAsync<T>(Func<UserManager<MeshsteadUser>, Task<T>> act)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        return await act(scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>());
    }

    private Task<MeshsteadUser> LoginAsync(Guid person) => WithUsersAsync(async users => (await users.FindByIdAsync(person.ToString()))!);

    /// <summary>The login the passkey registration makes: the placeholder name, no password, one passkey.</summary>
    private Task PasskeyLoginAsync(Guid person) =>
        WithUsersAsync(async users =>
        {
            var user = new MeshsteadUser { Id = person, PersonId = person, UserName = person.ToString("N") };
            (await users.CreateAsync(user)).Succeeded.ShouldBeTrue();
            (await users.AddOrUpdatePasskeyAsync(user, AuthCallerTests.FakePasskey())).Succeeded.ShouldBeTrue();
            return true;
        });

    [Fact]
    public async Task me_sign_in_says_how_i_sign_in()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda Jones");
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff J");
        await PasskeyLoginAsync(amanda.PersonId);
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", PasswordA);

        (await InfoAsync(amanda.PersonId)).ShouldBe(new MySignInInfo(null, true, false, "amanda.jones", PasskeyCount: 1));
        (await InfoAsync(jeff.PersonId)).ShouldBe(new MySignInInfo("jeff.j", false, true, ""));

        var now = f.Clock.GetUtcNow();
        (await InfoAsync(amanda.PersonId, now.AddMinutes(-2))).RecentSignIn.ShouldBeTrue();
        (await InfoAsync(amanda.PersonId, now.AddMinutes(-11))).RecentSignIn.ShouldBeFalse();
        (await InfoAsync(jeff.PersonId)).CanRemovePassword.ShouldBeFalse();

        // Giving Jeff a passkey allows removing the password unless SsoOnly is enabled without OIDC.
        await WithUsersAsync(async users =>
        {
            var login = (await users.FindByIdAsync(jeff.PersonId.ToString()))!;
            var pk = new UserPasskeyInfo([99, 2, 3], [4, 5, 6], DateTimeOffset.UnixEpoch, 0, [], isUserVerified: true, isBackupEligible: false, isBackedUp: false, [7], [8]);
            (await users.AddOrUpdatePasskeyAsync(login, pk)).Succeeded.ShouldBeTrue();
            return true;
        });
        var withPasskey = await InfoAsync(jeff.PersonId);
        withPasskey.PasskeyCount.ShouldBe(1);
        withPasskey.CanRemovePassword.ShouldBeTrue();
        withPasskey.SsoOnly.ShouldBeFalse();

        var orgId = await OrgIdAsync(setup.PersonId);
        await SetOidcAsync(orgId, enabled: true, ssoOnly: true);
        var ssoOnlyInfo = await InfoAsync(jeff.PersonId);
        ssoOnlyInfo.SsoOnly.ShouldBeTrue();
        ssoOnlyInfo.CanRemovePassword.ShouldBeFalse();
    }

    private async Task<Guid> OrgIdAsync(Guid personId)
    {
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        return (await session.LoadAsync<Meshstead.Orgs.Person>(personId))!.OrgId;
    }

    private async Task SetOidcAsync(Guid orgId, bool enabled, bool ssoOnly, string issuer = "https://idp.example.test")
    {
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(new Meshstead.Auth.OidcProviderConfig
        {
            OrgId = orgId,
            Enabled = enabled,
            SsoOnly = ssoOnly,
            IssuerUrl = issuer,
            ClientId = "client-id",
        });
        await session.SaveChangesAsync();
    }

    private async Task LinkOidcAsync(Guid orgId, Guid personId, string issuer = "https://idp.example.test")
    {
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(new Meshstead.Auth.ExternalLoginLink
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            PersonId = personId,
            Issuer = issuer,
            Subject = personId.ToString("N"),
            LinkedAt = f.Clock.GetUtcNow(),
        });
        await session.SaveChangesAsync();
    }

    private Task<IScenarioResult> DeletePasswordAsync(Guid person, DateTimeOffset? signedInAt = null) =>
        f.Host.Scenario(s =>
        {
            var from = TestAddresses.Next();
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = from);
            s.AsPerson(person);
            if (signedInAt is { } at)
                s.WithRequestHeader(TestAuthHandler.SignedInAtHeader, at.ToString("O", CultureInfo.InvariantCulture));
            s.Delete.Url("/api/me/password");
            s.IgnoreStatusCode();
        });

    [Fact]
    public async Task deleting_password_requires_another_method_and_recent_signin_and_resets_username()
    {
        var setup = await f.SetupOrgAsync();
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff J");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", PasswordA);
        var now = f.Clock.GetUtcNow();

        // Password-only cannot remove password (409).
        var lastMethod = await DeletePasswordAsync(jeff.PersonId, now.AddMinutes(-1));
        Status(lastMethod).ShouldBe(409);
        (await TitleAsync(lastMethod)).ShouldBe(SignInRules.LastSignInMethodTitle);

        // Add a passkey; stale sign-in is 403.
        await WithUsersAsync(async users =>
        {
            var login = (await users.FindByIdAsync(jeff.PersonId.ToString()))!;
            return (await users.AddOrUpdatePasskeyAsync(login, AuthCallerTests.FakePasskey())).Succeeded;
        });
        var stale = await DeletePasswordAsync(jeff.PersonId, now.AddMinutes(-11));
        Status(stale).ShouldBe(403);
        (await TitleAsync(stale)).ShouldBe(SignInRules.NotRecentReverifyTitle);

        // Recent sign-in with passkey removes password and resets UserName to PersonId.ToString("N").
        var ok = await DeletePasswordAsync(jeff.PersonId, now.AddMinutes(-2));
        Status(ok).ShouldBe(204);
        var updated = await LoginAsync(jeff.PersonId);
        updated.PasswordHash.ShouldBeNull();
        updated.UserName.ShouldBe(jeff.PersonId.ToString("N"));
        Status(await SignInAsync("jeff.j", PasswordA)).ShouldBe(401);

        // Deleting again when no password is set returns 404.
        Status(await DeletePasswordAsync(jeff.PersonId, now)).ShouldBe(404);
    }

    [Fact]
    public async Task deleting_password_is_allowed_under_sso_only_when_oidc_is_linked()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        await PasswordLogins.CreateAsync(f, amanda.PersonId, "amanda", PasswordA);
        var orgId = await OrgIdAsync(setup.PersonId);
        await SetOidcAsync(orgId, enabled: true, ssoOnly: true);
        await LinkOidcAsync(orgId, amanda.PersonId);

        var r = await DeletePasswordAsync(amanda.PersonId, f.Clock.GetUtcNow());
        Status(r).ShouldBe(204);
        var updated = await LoginAsync(amanda.PersonId);
        updated.PasswordHash.ShouldBeNull();
        updated.UserName.ShouldBe(amanda.PersonId.ToString("N"));
    }

    /// <summary>A wrong current password is refused and counted toward the lockout; a login with no password has nothing to match.</summary>
    [Fact]
    public async Task changing_needs_the_current_password()
    {
        var setup = await f.SetupOrgAsync();
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff J");
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", PasswordA);
        await PasskeyLoginAsync(amanda.PersonId);
        var stampBefore = (await LoginAsync(jeff.PersonId)).SecurityStamp;

        var wrong = await PostAsync(jeff.PersonId, "/api/me/password", new { currentPassword = "not-the-password-4471", newPassword = PasswordB });
        Status(wrong).ShouldBe(400);
        (await TitleAsync(wrong)).ShouldBe(SignInRules.WrongCurrentTitle);
        (await LoginAsync(jeff.PersonId)).AccessFailedCount.ShouldBe(1, "a wrong current password counts");

        var none = await PostAsync(amanda.PersonId, "/api/me/password", new { currentPassword = PasswordA, newPassword = PasswordB });
        Status(none).ShouldBe(400, "no password yet");
        (await TitleAsync(none)).ShouldBe(SignInRules.WrongCurrentTitle);

        var right = await PostAsync(jeff.PersonId, "/api/me/password", new { currentPassword = PasswordA, newPassword = PasswordB });
        Status(right).ShouldBe(204);
        Ticket(right).Principal.FindFirst("amr")?.Value.ShouldBe("pwd", "this session is signed in again");

        Status(await SignInAsync("jeff.j", PasswordA)).ShouldBe(401, "the old password");
        Status(await SignInAsync("jeff.j", PasswordB)).ShouldBe(204, "the new password");
        (await LoginAsync(jeff.PersonId)).SecurityStamp.ShouldNotBe(stampBefore);
    }

    /// <summary>
    /// The person's open chats close only once the answer carrying the new cookie has gone: closed earlier, this tab's hub reconnects
    /// with the old cookie, which the stamp check refuses and signs out, deleting the new one.
    /// </summary>
    [Fact]
    public async Task a_change_closes_open_chats_after_the_new_cookie_is_sent()
    {
        var setup = await f.SetupOrgAsync();
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff J");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", PasswordA);
        HttpContext? request = null;
        bool? sentAtAbort = null;
        var connection = new RecordingConnection(() => sentAtAbort = request?.Response.HasStarted);
        f.Host.Services.GetRequiredService<ConnectionRegistry>().Add(connection, new PersonId(jeff.PersonId));

        var r = await f.Host.Scenario(s =>
        {
            var from = TestAddresses.Next();
            s.ConfigureHttpContext(c => { c.Connection.RemoteIpAddress = from; request = c; });
            s.AsPerson(jeff.PersonId);
            s.Post.Json(new { currentPassword = PasswordA, newPassword = PasswordB }).ToUrl("/api/me/password");
            s.IgnoreStatusCode();
        });

        Status(r).ShouldBe(204);
        (await connection.WhenAborted()).ShouldBeTrue("the open chat is closed");
        sentAtAbort.ShouldBe(true, "the answer had started (its cookie sent) when the chat closed");
    }

    [Fact]
    public async Task renaming_needs_the_password()
    {
        var setup = await f.SetupOrgAsync();
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff J");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", PasswordA);

        var wrong = await PostAsync(jeff.PersonId, "/api/me/sign-in-name", new { name = "jeffj", password = "not-the-password-4471" });
        Status(wrong).ShouldBe(400);
        (await TitleAsync(wrong)).ShouldBe(SignInRules.WrongCurrentTitle);

        var right = await PostAsync(jeff.PersonId, "/api/me/sign-in-name", new { name = "JeffJ", password = PasswordA });
        Status(right).ShouldBe(204);
        Ticket(right).Principal.Identity!.Name.ShouldBe(jeff.PersonId.ToString("N"), "the cookie's name is the person id, never the sign-in name");

        Status(await SignInAsync("jeffj", PasswordA)).ShouldBe(204, "the new name");
        Status(await SignInAsync("jeff.j", PasswordA)).ShouldBe(401, "the old name");
    }

    /// <summary>
    /// Adding a password asks for nothing already known, so it needs a sign-in in the last ten minutes, and the cookie it issues keeps
    /// that sign-in's time rather than starting the ten minutes again, and its persistence: a session cookie stays one.
    /// </summary>
    [Fact]
    public async Task adding_a_password_needs_a_recent_sign_in()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        await PasskeyLoginAsync(amanda.PersonId);
        var body = new { name = "amanda", password = PasswordA };
        var now = f.Clock.GetUtcNow();

        var stale = await PostAsync(amanda.PersonId, "/api/me/password/new", body, now.AddMinutes(-11));
        Status(stale).ShouldBe(403);
        (await TitleAsync(stale)).ShouldBe(SignInRules.NotRecentTitle);

        var recentAt = now.AddMinutes(-2);
        var recent = await PostAsync(amanda.PersonId, "/api/me/password/new", body, recentAt);
        Status(recent).ShouldBe(204);
        var ticket = Ticket(recent);
        ticket.Principal.FindFirst("amr")?.Value.ShouldBe("pwd");
        ticket.Properties.Items[SignIns.SignedInAtItem].ShouldBe(recentAt.ToString("O", CultureInfo.InvariantCulture), "the original sign-in time");
        // The test handler's session is not persistent, as a passkey sign-in's is: adding a password must not make it outlive the browser.
        recent.Context.Response.Headers.SetCookie.ShouldContain(c => c != null && c.StartsWith("meshstead.auth=", StringComparison.Ordinal)
            && !c.Contains("expires=", StringComparison.OrdinalIgnoreCase), "a session cookie, as the session was");

        Status(await SignInAsync("amanda", PasswordA)).ShouldBe(204);

        var again = await PostAsync(amanda.PersonId, "/api/me/password/new", body, f.Clock.GetUtcNow());
        Status(again).ShouldBe(409);
        (await TitleAsync(again)).ShouldBe(SignInRules.AlreadyHasPasswordTitle);
    }
}
