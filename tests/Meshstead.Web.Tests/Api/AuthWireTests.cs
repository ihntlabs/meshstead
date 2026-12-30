using System.Text.Json;
using Marten;
using Meshstead.Identity;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The Auth and Setup routes on the wire, as they answered before Task 1.3 converted their files (origin/dev 313b81c): the status,
/// content type and body of every refusal, and the empty answers of the sign-in, sign-out and setup. Every title is the literal the
/// endpoints answered then, never an endpoint's own constant (a test that read the constant would move with it), and every titled
/// body is compared with what <c>Results.Problem(statusCode, title)</c> writes with the test host's services, which is what they
/// wrote. These tests name nothing of the new code, so they run unchanged against the old.
/// </summary>
[Collection("meshstead")]
public class AuthWireTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string InviteTitle = "This invite link isn't valid any more.";

    private Task<Alba.IScenarioResult> PostAsync(string url, object? body, string? cookies = null) =>
        f.Host.Scenario(s =>
        {
            if (body is null) s.Post.Url(url); else s.Post.Json(body).ToUrl(url);
            if (cookies is not null) s.WithRequestHeader("Cookie", cookies);
            s.IgnoreStatusCode();
        });

    /// <summary>The cookies a response set, as a request sends them back (the ceremony's state rides in one).</summary>
    private static string CookiesOf(Alba.IScenarioResult r) =>
        string.Join("; ", r.Context.Response.Headers.SetCookie.Where(c => c is not null).Select(c => c!.Split(';')[0]));

    /// <summary>A WebAuthn credential no authenticator made: well formed enough for Identity to try it, and refused.</summary>
    private static readonly object BogusCredential = new
    {
        id = "AAAA", rawId = "AAAA", type = "public-key",
        response = new { clientDataJSON = "e30", attestationObject = "oA" },
        clientExtensionResults = new { },
    };

    private static void SetsNoAuthCookie(Alba.IScenarioResult r, string why) =>
        r.Context.Response.Headers.SetCookie.Where(c => c is not null && c.StartsWith("meshstead.auth=", StringComparison.Ordinal) && !c.StartsWith("meshstead.auth=;", StringComparison.Ordinal))
            .ShouldBeEmpty(why);

    /// <summary>What an <see cref="IResult"/> writes with the test host's services: the bytes a refusal sent before.</summary>
    private async Task<string> OldBodyAsync(IResult result)
    {
        using var scope = f.Host.Services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        using var body = new MemoryStream();
        context.Response.Body = body;
        await result.ExecuteAsync(context);
        return System.Text.Encoding.UTF8.GetString(body.ToArray());
    }

    private async Task ShouldBeTheOldProblemAsync(Alba.IScenarioResult r, int status, string title, string why, string? detail = null)
    {
        r.Context.Response.StatusCode.ShouldBe(status, why);
        r.Context.Response.ContentType.ShouldStartWith("application/problem+json", customMessage: why);
        (await r.ReadAsTextAsync()).ShouldBe(await OldBodyAsync(Results.Problem(statusCode: status, title: title, detail: detail)), why);
    }

    private static async Task ShouldBeEmptyAsync(Alba.IScenarioResult r, int status, string why)
    {
        r.Context.Response.StatusCode.ShouldBe(status, why);
        r.Context.Response.ContentType.ShouldBeNull(why);
        (await r.ReadAsTextAsync()).ShouldBe("", why);
    }

    private async Task EditAsync<T>(string id, Action<T> change) where T : class
    {
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var doc = (await session.LoadAsync<T>(id)).ShouldNotBeNull();
        change(doc);
        session.Store(doc);
        await session.SaveChangesAsync();
    }

    /// <summary>
    /// The invite gate both registration routes ask first (it moved into their <c>LoadAsync</c>): every invite that cannot be used is the
    /// same titled 403, whatever the reason, before any ceremony, and nothing is written for it. Control: a usable invite gets the
    /// creation options.
    /// </summary>
    [Fact]
    public async Task an_invite_that_cannot_be_used_is_the_same_titled_403_on_both_registration_routes()
    {
        var setup = await f.SetupOrgAsync();
        var used = await f.AddPersonAsync(setup.PersonId, "Used");
        var expired = await f.AddPersonAsync(setup.PersonId, "Expired");
        var orphaned = await f.AddPersonAsync(setup.PersonId, "Orphaned");
        await EditAsync<Invite>(Invite.HashCode(used.InviteCode), i => i.UsedAt = DateTimeOffset.UtcNow);
        await EditAsync<Invite>(Invite.HashCode(expired.InviteCode), i => i.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1));
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Delete<Person>(orphaned.PersonId);
            await session.SaveChangesAsync();
        }

        foreach (var (why, code) in new[]
                 {
                     ("a code that names no invite", "no-such-invite"), ("an empty code", ""), ("a blank code", "  "),
                     ("a used invite", used.InviteCode), ("an expired invite", expired.InviteCode), ("an invite whose person is gone", orphaned.InviteCode),
                 })
        {
            await ShouldBeTheOldProblemAsync(await PostAsync("/api/auth/passkey/register/options", new { inviteCode = code }), 403, InviteTitle, $"options, {why}");
            await ShouldBeTheOldProblemAsync(await PostAsync("/api/auth/passkey/register", new { inviteCode = code, credential = new { id = "x" } }), 403, InviteTitle,
                $"register, {why}");
        }

        await using (var q = f.Query())
        {
            (await q.LoadAsync<Invite>(Invite.HashCode(expired.InviteCode))).ShouldNotBeNull().UsedAt.ShouldBeNull("a refused registration writes nothing");
            (await q.LoadAsync<Person>(expired.PersonId)).ShouldNotBeNull().HasLogin.ShouldBeFalse("a refused registration writes nothing");
        }

        var options = await PostAsync("/api/auth/passkey/register/options", new { inviteCode = setup.InviteCode });
        options.Context.Response.StatusCode.ShouldBe(200, "control: a usable invite");
        options.Context.Response.ContentType.ShouldBe("application/json");
        using var json = JsonDocument.Parse(await options.ReadAsTextAsync());
        json.RootElement.GetProperty("user").GetProperty("id").GetString().ShouldNotBeNullOrEmpty();
        json.RootElement.GetProperty("challenge").GetString().ShouldNotBeNullOrEmpty();
    }

    /// <summary>
    /// A usable invite with a credential, but no ceremony underway (no creation options were asked for in this browser): Identity
    /// throws ("No passkey attestation is underway"), which is a 500, as it was on origin/dev, and the invite is not used up. (A ceremony
    /// that did run but does not verify is the next test's 400; another person's verified ceremony, the invite's 403, needs an
    /// authenticator, so it is <c>AuthCallerTests</c>' with a fake sign-in manager.)
    /// </summary>
    [Fact]
    public async Task a_registration_with_no_ceremony_underway_fails_as_before_and_writes_nothing()
    {
        var setup = await f.SetupOrgAsync();

        var r = await PostAsync("/api/auth/passkey/register", new { inviteCode = setup.InviteCode, credential = new { id = "x" } });

        r.Context.Response.StatusCode.ShouldBe(500);
        (await r.ReadAsTextAsync()).ShouldContain("No passkey attestation is underway.");
        await using var q = f.Query();
        (await q.LoadAsync<Invite>(Invite.HashCode(setup.InviteCode))).ShouldNotBeNull().UsedAt.ShouldBeNull("nothing is written");
        (await q.LoadAsync<Person>(setup.PersonId)).ShouldNotBeNull().HasLogin.ShouldBeFalse("nothing is written");
    }

    /// <summary>
    /// A registration whose ceremony is underway (the creation options asked for, their cookie sent back) with a credential no
    /// authenticator made: Identity does not verify it, which is the titled 400 with Identity's reason as its detail, the bytes
    /// <c>Results.Problem</c> wrote. The same for another invite's ceremony cookie. No login is created, no auth cookie is set, nothing of
    /// ours is written, and the invite can still be used. (Adopted from review 1's P2, strengthened to the 400 and the login.)
    /// </summary>
    [Fact]
    public async Task a_registration_whose_ceremony_does_not_verify_is_a_titled_400_and_creates_no_login()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        var gus = await f.AddPersonAsync(setup.PersonId, "Gus");

        foreach (var (why, optionsFor) in new[] { ("her own ceremony", amanda.InviteCode), ("another invite's ceremony", gus.InviteCode) })
        {
            var options = await PostAsync("/api/auth/passkey/register/options", new { inviteCode = optionsFor });
            options.Context.Response.StatusCode.ShouldBe(200, $"control, {why}: the ceremony is underway");
            var r = await PostAsync("/api/auth/passkey/register", new { inviteCode = amanda.InviteCode, credential = BogusCredential }, CookiesOf(options));

            string? detail;
            using (var json = JsonDocument.Parse(await r.ReadAsTextAsync()))
                detail = json.RootElement.TryGetProperty("detail", out var d) ? d.GetString() : null;
            detail.ShouldNotBeNullOrEmpty($"{why}: Identity's reason is the detail");
            await ShouldBeTheOldProblemAsync(r, 400, "The passkey could not be verified.", why, detail);
            SetsNoAuthCookie(r, why);
        }

        using (var scope = f.Host.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>().FindByIdAsync(amanda.PersonId.ToString()))
                .ShouldBeNull("no login is created for a ceremony that does not verify");
        await using (var q = f.Query())
        {
            (await q.LoadAsync<Invite>(Invite.HashCode(amanda.InviteCode))).ShouldNotBeNull().UsedAt.ShouldBeNull("the invite is not used up");
            (await q.LoadAsync<Person>(amanda.PersonId)).ShouldNotBeNull().HasLogin.ShouldBeFalse();
        }
        (await PostAsync("/api/auth/passkey/register/options", new { inviteCode = amanda.InviteCode })).Context.Response.StatusCode
            .ShouldBe(200, "the invite can still be used");
    }

    /// <summary>
    /// A sign-in whose ceremony is underway (the request options asked for, their cookie sent back) with a credential no authenticator
    /// made: Identity refuses it as a result, not a throw (nothing is logged as rejected), which is an empty 401 with no auth cookie.
    /// (Adopted from review 1's P3: it reaches the path a 204-on-refusal mutation would open.)
    /// </summary>
    [Fact]
    public async Task a_sign_in_with_a_ceremony_underway_but_a_credential_no_authenticator_made_is_an_empty_401()
    {
        await f.SetupOrgAsync();
        var options = await PostAsync("/api/auth/passkey/signin/options", null);
        options.Context.Response.StatusCode.ShouldBe(200, "control: the ceremony is underway");

        var r = await PostAsync("/api/auth/passkey/signin", new { credential = BogusCredential }, CookiesOf(options));

        await ShouldBeEmptyAsync(r, 401, "a credential no authenticator made");
        SetsNoAuthCookie(r, "a refused sign-in");
        f.Logs.Entries.ShouldNotContain(e => e.Contains("Passkey sign-in rejected.", StringComparison.Ordinal), "the refusal was a result, not a throw");
    }

    [Fact]
    public async Task a_sign_in_that_fails_is_an_empty_401_and_sets_no_cookie()
    {
        await f.SetupOrgAsync();
        foreach (var (why, body) in new (string, object)[]
                 {
                     ("a credential no ceremony made", new { credential = new { id = "x" } }),
                     ("a credential that is not an object", new { credential = "x" }),
                 })
        {
            var r = await PostAsync("/api/auth/passkey/signin", body);
            await ShouldBeEmptyAsync(r, 401, why);
            r.Context.Response.Headers.SetCookie.Where(c => c is not null && c.StartsWith("meshstead.auth=", StringComparison.Ordinal) && !c.StartsWith("meshstead.auth=;", StringComparison.Ordinal))
                .ShouldBeEmpty(why);
        }
    }

    [Fact]
    public async Task the_sign_in_options_are_identitys_json()
    {
        await f.SetupOrgAsync();
        var r = await PostAsync("/api/auth/passkey/signin/options", null);
        r.Context.Response.StatusCode.ShouldBe(200);
        r.Context.Response.ContentType.ShouldBe("application/json");
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        json.RootElement.GetProperty("challenge").GetString().ShouldNotBeNullOrEmpty();
    }

    /// <summary>Signing out is an empty 204 that clears the sign-in cookie, for a signed-in caller and for nobody (the route is anonymous).</summary>
    [Fact]
    public async Task signing_out_is_an_empty_204_that_clears_the_cookie()
    {
        var setup = await f.SetupOrgAsync();
        foreach (var (why, person) in new (string, Guid?)[] { ("nobody signed in", null), ("a signed-in person", setup.PersonId) })
        {
            var r = await f.Host.Scenario(s =>
            {
                if (person is { } p) s.AsPerson(p);
                s.Post.Url("/api/auth/signout");
                s.IgnoreStatusCode();
            });
            await ShouldBeEmptyAsync(r, 204, why);
            r.Context.Response.Headers.SetCookie.ShouldContain(c => c != null && c.StartsWith("meshstead.auth=;", StringComparison.Ordinal), why);
        }
    }

    /// <summary>
    /// Setup's refusals, in order: once an org exists it is a 409 whatever else the request says (a wrong token, bad names), so a done
    /// setup stays closed; before that, a token that does not match is a 403 whatever the names; then the names. Nothing is written for
    /// any of them.
    /// </summary>
    [Fact]
    public async Task setup_refuses_in_order_and_stays_closed_once_done()
    {
        var bad = new { token = "wrong-token-fake", orgName = "X", adminDisplayName = "Mallory" };
        await ShouldBeTheOldProblemAsync(await PostAsync("/api/setup", bad), 403, "The setup token is not valid.", "a wrong token");
        await ShouldBeTheOldProblemAsync(await PostAsync("/api/setup", new { token = "wrong-token-fake", orgName = " ", adminDisplayName = "" }), 403,
            "The setup token is not valid.", "a wrong token is refused before the names are read");
        foreach (var (why, org, admin) in new[] { ("a blank org name", " ", "Jeff"), ("a blank admin name", "Johnsons", ""), ("an org name too long", new string('n', 101), "Jeff") })
            await ShouldBeTheOldProblemAsync(await PostAsync("/api/setup", new { token = MeshsteadFixture.SetupToken, orgName = org, adminDisplayName = admin }), 400,
                "Your organization's name and your own are required (up to 100 characters each).", why);
        await using (var q = f.Query()) (await q.Query<Organization>().AnyAsync()).ShouldBeFalse("a refused setup writes nothing");

        await f.SetupOrgAsync();
        foreach (var (why, body) in new (string, object)[]
                 {
                     ("the right token", new { token = MeshsteadFixture.SetupToken, orgName = "Second", adminDisplayName = "Mallory" }),
                     ("a wrong token", bad),
                     ("bad names", new { token = MeshsteadFixture.SetupToken, orgName = " ", adminDisplayName = "" }),
                 })
            await ShouldBeTheOldProblemAsync(await PostAsync("/api/setup", body), 409, "Setup has already been completed.", $"after setup, {why}");
        await using (var q = f.Query()) (await q.Query<Organization>().CountAsync()).ShouldBe(1);
    }

    /// <summary>
    /// The setup lock: of two setups that both found no org, only one commits. Here the other one's lock is already there (it has
    /// committed its lock, as a winner between this request's check and its commit would have), so this one's insert of the same id
    /// fails with 409 Conflict (<c>DocumentAlreadyExistsException</c> middleware in <c>Program.cs</c>), and no second org, admin or invite
    /// is written. Control: without a lock the same request sets up.
    /// </summary>
    [Fact]
    public async Task a_setup_that_loses_the_lock_writes_nothing()
    {
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Insert(new Meshstead.Web.Setup.SetupLock());
            await session.SaveChangesAsync();
        }

        var lost = await PostAsync("/api/setup", new { token = MeshsteadFixture.SetupToken, orgName = "Johnsons", adminDisplayName = "Jeff" });
        lost.Context.Response.StatusCode.ShouldBe(409, "the lost race: the lock's duplicate insert is answered 409 Conflict without leaking the document id");
        await using (var q = f.Query())
        {
            (await q.Query<Organization>().AnyAsync()).ShouldBeFalse("the loser writes no org");
            (await q.Query<Person>().AnyAsync()).ShouldBeFalse("the loser writes no admin");
            (await q.Query<Invite>().AnyAsync()).ShouldBeFalse("the loser writes no invite");
        }

        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Delete<Meshstead.Web.Setup.SetupLock>("setup");
            await session.SaveChangesAsync();
        }
        await f.SetupOrgAsync();
    }

    /// <summary>
    /// A setup request never puts its token in the log: neither a wrong one nor the right one, refused or accepted (the startup link is
    /// the one place the token is logged, <c>SetupTokenTests.issue_logs_the_link_not_a_bare_token</c>).
    /// </summary>
    [Fact]
    public async Task a_setup_request_never_logs_its_token()
    {
        const string wrong = "wrong-token-fake-0f3c";
        await PostAsync("/api/setup", new { token = wrong, orgName = "X", adminDisplayName = "Mallory" });
        await f.SetupOrgAsync();
        await PostAsync("/api/setup", new { token = wrong, orgName = "X", adminDisplayName = "Mallory" });

        f.Logs.Entries.ShouldNotBeEmpty("control: the requests were logged");
        f.Logs.Entries.Where(e => e.Contains(wrong, StringComparison.Ordinal) || e.Contains(MeshsteadFixture.SetupToken, StringComparison.Ordinal))
            .ToList().ShouldBeEmpty("a setup token reached the log");
    }
}
