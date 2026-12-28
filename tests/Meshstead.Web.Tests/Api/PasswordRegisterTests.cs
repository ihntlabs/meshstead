using System.Security.Claims;
using System.Text.Json;
using Meshstead.Identity;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// <c>POST /api/auth/password/register</c> and <c>POST /api/auth/invite</c>: an invite link sets a sign-in name and a password and signs
/// in; a new link resets the password (the old one stops working, the stamp changes, open chats close) and keeps a chosen name; the rules
/// answer with their titles and write nothing; an invite redeems once, even when two registrations race.
/// </summary>
[Collection("meshstead")]
public class PasswordRegisterTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Url = "/api/auth/password/register";
    private const string PasswordA = "correct horse battery";
    private const string PasswordB = "another long passphrase";

    private Task<IScenarioResult> PostAsync(string url, object body) =>
        f.Host.Scenario(s =>
        {
            var from = TestAddresses.Next();
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = from);
            s.Post.Json(body).ToUrl(url);
            s.IgnoreStatusCode();
        });

    private Task<IScenarioResult> RegisterAsync(string code, string? name, string password) =>
        PostAsync(Url, new { inviteCode = code, name, password });

    private Task<IScenarioResult> SignInAsync(string name, string password) =>
        PostAsync("/api/auth/password/signin", new { name, password });

    private static int Status(IScenarioResult r) => r.Context.Response.StatusCode;

    private static async Task<string?> TitleAsync(IScenarioResult r)
    {
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.GetProperty("title").GetString();
    }

    private static string? AuthCookie(IScenarioResult r) =>
        r.Context.Response.Headers.SetCookie.FirstOrDefault(c => c is not null && c.StartsWith("meshstead.auth=", StringComparison.Ordinal)
            && !c.StartsWith("meshstead.auth=;", StringComparison.Ordinal));

    private async Task<T> WithUsersAsync<T>(Func<UserManager<MeshsteadUser>, Task<T>> act)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        return await act(scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>());
    }

    private Task<MeshsteadUser?> LoginAsync(Guid person) => WithUsersAsync(users => users.FindByIdAsync(person.ToString()));

    private async Task<Invite> InviteAsync(string code)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<Invite>(Invite.HashCode(code))).ShouldNotBeNull();
    }

    private async Task<string> NewLinkAsync(Guid admin, Guid person)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { }).ToUrl($"/api/people/{person}/invite");
            s.StatusCodeShouldBe(200);
        });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.GetProperty("inviteCode").GetString().ShouldNotBeNull();
    }

    private async Task EditInviteAsync(string code, Action<Invite> change)
    {
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var invite = (await session.LoadAsync<Invite>(Invite.HashCode(code)))!;
        change(invite);
        session.Store(invite);
        await session.SaveChangesAsync();
    }

    [Fact]
    public async Task an_invite_sets_a_name_and_password_and_signs_in()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");

        var info = await PostAsync("/api/auth/invite", new { inviteCode = amanda.InviteCode });
        Status(info).ShouldBe(200);
        (await info.ReadAsJsonAsync<InviteInfo>()).ShouldBe(new InviteInfo("Amanda", false, "amanda"));

        var r = await RegisterAsync(amanda.InviteCode, "amanda", PasswordA);

        Status(r).ShouldBe(204);
        AuthCookie(r).ShouldNotBeNull();
        Status(await SignInAsync("amanda", PasswordA)).ShouldBe(204);
        (await InviteAsync(amanda.InviteCode)).UsedAt.ShouldNotBeNull();
        await using var q = f.Query();
        (await q.LoadAsync<Person>(amanda.PersonId)).ShouldNotBeNull().HasLogin.ShouldBeTrue();
    }

    [Fact]
    public async Task a_bad_invite_is_refused_before_anything()
    {
        var setup = await f.SetupOrgAsync();
        var used = await f.AddPersonAsync(setup.PersonId, "Amanda");
        var expired = await f.AddPersonAsync(setup.PersonId, "Gus");
        await EditInviteAsync(used.InviteCode, i => i.UsedAt = DateTimeOffset.UtcNow);
        await EditInviteAsync(expired.InviteCode, i => i.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1));

        foreach (var (why, code) in new[] { ("used", used.InviteCode), ("expired", expired.InviteCode), ("unknown", "no-such-invite") })
        {
            var r = await RegisterAsync(code, "someone", PasswordA);
            Status(r).ShouldBe(403, why);
            (await TitleAsync(r)).ShouldBe(Invites.InvalidTitle, why);
        }

        (await LoginAsync(used.PersonId)).ShouldBeNull("no login created");
        (await LoginAsync(expired.PersonId)).ShouldBeNull("no login created");
    }

    [Fact]
    public async Task the_rules_answer_with_their_titles()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        await PasswordLogins.CreateAsync(f, Guid.NewGuid(), "amanda", PasswordA);

        foreach (var (why, name, password, status, title) in new[]
                 {
                     ("an invalid name", "x", PasswordB, 400, SignInRules.NameRuleTitle),
                     ("a name another login has", "Amanda", PasswordB, 409, SignInRules.NameTakenTitle),
                     ("a short password", "amanda.j", "short", 400, SignInRules.PasswordLengthTitle),
                 })
        {
            var r = await RegisterAsync(amanda.InviteCode, name, password);
            Status(r).ShouldBe(status, why);
            (await TitleAsync(r)).ShouldBe(title, why);
            (await InviteAsync(amanda.InviteCode)).UsedAt.ShouldBeNull($"{why}: the invite is still usable");
            (await LoginAsync(amanda.PersonId)).ShouldBeNull($"{why}: no login written");
        }
    }

    /// <summary>Review Focus 3: a reset link replaces the password at once, and the security stamp changes.</summary>
    [Fact]
    public async Task a_reset_link_replaces_the_password()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        await PasswordLogins.CreateAsync(f, amanda.PersonId, "amanda", PasswordA);
        var stampBefore = (await LoginAsync(amanda.PersonId))!.SecurityStamp;
        var link = await NewLinkAsync(setup.PersonId, amanda.PersonId);

        Status(await RegisterAsync(link, null, PasswordB)).ShouldBe(204);

        Status(await SignInAsync("amanda", PasswordA)).ShouldBe(401, "the old password");
        Status(await SignInAsync("amanda", PasswordB)).ShouldBe(204, "the new password");
        (await LoginAsync(amanda.PersonId))!.SecurityStamp.ShouldNotBe(stampBefore);
    }

    /// <summary>Review Focus 4: a person who has chosen a name is not asked for one, and a name sent anyway is ignored.</summary>
    [Fact]
    public async Task a_person_with_a_name_keeps_it()
    {
        var setup = await f.SetupOrgAsync();
        var jeff = await f.AddPersonAsync(setup.PersonId, "Jeff J");
        await PasswordLogins.CreateAsync(f, jeff.PersonId, "jeff.j", PasswordA);
        var link = await NewLinkAsync(setup.PersonId, jeff.PersonId);

        var info = await PostAsync("/api/auth/invite", new { inviteCode = link });
        Status(info).ShouldBe(200);
        (await info.ReadAsJsonAsync<InviteInfo>()).ShouldBe(new InviteInfo("Jeff J", true, "", "jeff.j"));

        Status(await RegisterAsync(link, "other", PasswordB)).ShouldBe(204);

        (await LoginAsync(jeff.PersonId))!.UserName.ShouldBe("jeff.j");
        Status(await PostAsync("/api/auth/invite", new { inviteCode = link })).ShouldBe(403, "a used invite");
    }

    /// <summary>
    /// Two registrations at once: one signs in, the other gets the invite's 403, and one password is set. Two requests rarely overlap
    /// inside the claim, so the claim itself is also raced directly: two copies of the invite as two gates read it, claimed in turn,
    /// and the second (stale) claim loses.
    /// </summary>
    [Fact]
    public async Task one_invite_redeems_once()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");

        var results = await Task.WhenAll(RegisterAsync(amanda.InviteCode, "amanda", PasswordA), RegisterAsync(amanda.InviteCode, "amanda", PasswordB));

        results.Select(Status).Order().ShouldBe([204, 403]);
        var (won, lost) = Status(results[0]) == 204 ? (PasswordA, PasswordB) : (PasswordB, PasswordA);
        var (wonOk, lostOk) = await WithUsersAsync(async users =>
        {
            var user = (await users.FindByIdAsync(amanda.PersonId.ToString())).ShouldNotBeNull();
            return (await users.CheckPasswordAsync(user, won), await users.CheckPasswordAsync(user, lost));
        });
        wonOk.ShouldBeTrue("the winner's password is set");
        lostOk.ShouldBeFalse("the loser's is not");

        var gus = await f.AddPersonAsync(setup.PersonId, "Gus");
        var first = await InviteAsync(gus.InviteCode);
        var second = await InviteAsync(gus.InviteCode);
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        (await Invites.ClaimAsync(store, first, DateTimeOffset.UtcNow, CancellationToken.None)).ShouldBeTrue("the first claim");
        (await Invites.ClaimAsync(store, second, DateTimeOffset.UtcNow, CancellationToken.None)).ShouldBeFalse("a claim read before the first committed");
    }

    /// <summary>
    /// A claim on the copy a gate read loses when, since that read, the admin withdrew the invite (a new link deletes the unused ones)
    /// or it expired; the withdrawn one is not put back.
    /// </summary>
    [Fact]
    public async Task a_claim_on_a_withdrawn_or_expired_invite_loses()
    {
        var setup = await f.SetupOrgAsync();
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();

        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        var withdrawn = await InviteAsync(amanda.InviteCode);
        await NewLinkAsync(setup.PersonId, amanda.PersonId);
        (await Invites.ClaimAsync(store, withdrawn, DateTimeOffset.UtcNow, CancellationToken.None)).ShouldBeFalse("a withdrawn invite");
        await using (var q = f.Query())
            (await q.LoadAsync<Invite>(Invite.HashCode(amanda.InviteCode))).ShouldBeNull("the withdrawn invite is not put back");

        var gus = await f.AddPersonAsync(setup.PersonId, "Gus");
        var expired = await InviteAsync(gus.InviteCode);
        (await Invites.ClaimAsync(store, expired, expired.ExpiresAt.AddSeconds(1), CancellationToken.None)).ShouldBeFalse("an invite expired since the gate");
        (await InviteAsync(gus.InviteCode)).UsedAt.ShouldBeNull();
    }

    /// <summary>
    /// "Signed out everywhere else": a cookie from a real sign-in, issued two minutes ago (past the one-minute interval), passes the
    /// security stamp check before the reset and is refused after it; the person's open chat connection is aborted.
    /// </summary>
    [Fact]
    public async Task a_reset_refuses_the_old_cookie_and_closes_open_chats()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        await PasswordLogins.CreateAsync(f, amanda.PersonId, "amanda", PasswordA);
        ClaimsPrincipal principal;
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var user = await scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>().FindByIdAsync(amanda.PersonId.ToString());
            principal = await scope.ServiceProvider.GetRequiredService<IUserClaimsPrincipalFactory<MeshsteadUser>>().CreateAsync(user!);
        }
        var connection = new RecordingConnection();
        f.Host.Services.GetRequiredService<ConnectionRegistry>().Add(connection, new PersonId(amanda.PersonId));

        async Task<ClaimsPrincipal?> ValidateAsync()
        {
            await using var scope = f.Host.Services.CreateAsyncScope();
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            var ticket = new AuthenticationTicket(principal, new AuthenticationProperties { IssuedUtc = DateTimeOffset.UtcNow.AddMinutes(-2) },
                IdentityConstants.ApplicationScheme);
            var context = new CookieValidatePrincipalContext(http,
                new AuthenticationScheme(IdentityConstants.ApplicationScheme, null, typeof(CookieAuthenticationHandler)), new CookieAuthenticationOptions(), ticket);
            // A refused cookie is signed out, which needs the request on the accessor.
            var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
            accessor.HttpContext = http;
            try
            {
                await SecurityStampValidator.ValidatePrincipalAsync(context);
            }
            finally
            {
                accessor.HttpContext = null;
            }
            return context.Principal;
        }

        (await ValidateAsync()).ShouldNotBeNull("control: the cookie passes before the reset");

        var link = await NewLinkAsync(setup.PersonId, amanda.PersonId);
        Status(await RegisterAsync(link, null, PasswordB)).ShouldBe(204);

        (await ValidateAsync()).ShouldBeNull("the old cookie is refused");
        (await connection.WhenAborted()).ShouldBeTrue("the open chat is closed");
    }
}
