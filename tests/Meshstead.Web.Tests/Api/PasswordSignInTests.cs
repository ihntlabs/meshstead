using System.Net;
using System.Text.Json;
using Meshstead.Identity;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// <c>POST /api/auth/password/signin</c>: the right name and password sign in, everything else is one 401, five wrong passwords lock the
/// login, a passkey still signs in past that lock, one address gets ten tries a minute, and every failure hashes once.
/// </summary>
[Collection("meshstead")]
public class PasswordSignInTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Url = "/api/auth/password/signin";
    private const string Password = "correct horse battery";

    private Task<IScenarioResult> SignInAsync(string? name, string? password, IPAddress? from) =>
        f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = from);
            s.Post.Json(new { name, password }).ToUrl(Url);
            s.IgnoreStatusCode();
        });

    private Task<IScenarioResult> SignInAsync(string? name, string? password) => SignInAsync(name, password, TestAddresses.Next());

    private Task<IScenarioResult> BadRegistrationAsync(IPAddress? from) =>
        f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = from);
            s.Post.Json(new { inviteCode = "not-an-invite", name = "someone", password = "another long passphrase" }).ToUrl("/api/auth/password/register");
            s.IgnoreStatusCode();
        });

    private static string? AuthCookie(IScenarioResult r) => AuthCookie(r.Context.Response.Headers.SetCookie);

    private static string? AuthCookie(IEnumerable<string?> setCookies) =>
        setCookies.FirstOrDefault(c => c is not null && c.StartsWith("meshstead.auth=", StringComparison.Ordinal) && !c.StartsWith("meshstead.auth=;", StringComparison.Ordinal));

    private static async Task<string?> TitleAsync(IScenarioResult r)
    {
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.GetProperty("title").GetString();
    }

    private async Task<T> WithUsersAsync<T>(Func<UserManager<MeshsteadUser>, Task<T>> act)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        return await act(scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>());
    }

    private async Task WithUsersAsync(Func<UserManager<MeshsteadUser>, Task> act)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        await act(scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>());
    }

    private Task SetLockoutEndAsync(Guid person, DateTimeOffset end) =>
        WithUsersAsync(async users => (await users.SetLockoutEndDateAsync((await users.FindByIdAsync(person.ToString()))!, end)).Succeeded.ShouldBeTrue());

    private async Task<Guid> CreateLoginWithPersonAsync(string name, string password)
    {
        var personId = Guid.NewGuid();
        await using (var s = f.Host.Services.GetRequiredService<Marten.IDocumentStore>().LightweightSession())
        {
            s.Store(new Meshstead.Orgs.Person { Id = personId, OrgId = Guid.NewGuid(), DisplayName = name, CreatedAt = f.Clock.GetUtcNow() });
            await s.SaveChangesAsync();
        }
        await PasswordLogins.CreateAsync(f, personId, name, password);
        return personId;
    }

    /// <summary>Review Focus 1: the name is trimmed and compared without regard to case. The cookie is persistent, as the passkey registration's is.</summary>
    [Fact]
    public async Task the_right_name_and_password_sign_in()
    {
        await CreateLoginWithPersonAsync("jeff.j", Password);

        var r = await SignInAsync(" Jeff.J ", Password);

        r.Context.Response.StatusCode.ShouldBe(204);
        var cookie = AuthCookie(r).ShouldNotBeNull();
        cookie.ShouldContain("expires=", Case.Insensitive, "a persistent cookie");
    }

    /// <summary>The same 401 bytes for a wrong password and for a name nobody has, and neither the name nor the password is logged.</summary>
    [Fact]
    public async Task a_wrong_password_and_an_unknown_name_get_the_same_401()
    {
        await PasswordLogins.CreateAsync(f, Guid.NewGuid(), "jeff.j", Password);
        f.Logs.Clear();

        var wrong = await SignInAsync("jeff.j", "not-the-password-4471");
        var unknown = await SignInAsync("nobody.here", Password);

        wrong.Context.Response.StatusCode.ShouldBe(401);
        unknown.Context.Response.StatusCode.ShouldBe(401);
        (await TitleAsync(wrong)).ShouldBe(SignInRules.SignInFailedTitle);
        (await unknown.ReadAsTextAsync()).ShouldBe(await wrong.ReadAsTextAsync());
        AuthCookie(wrong).ShouldBeNull();
        foreach (var secret in new[] { "jeff.j", "nobody.here", "not-the-password-4471", Password })
            f.Logs.Entries.ShouldNotContain(e => e.Contains(secret, StringComparison.OrdinalIgnoreCase), secret);
    }

    /// <summary>The fifth wrong password locks the login for 15 minutes, against the right password too; once the lock ends it signs in, and a sign-in clears the count a wrong password left.</summary>
    [Fact]
    public async Task five_wrong_passwords_lock_the_account()
    {
        var person = await CreateLoginWithPersonAsync("jeff.j", Password);

        for (var i = 1; i <= 5; i++)
            (await SignInAsync("jeff.j", "not-the-password-4471")).Context.Response.StatusCode.ShouldBe(401, $"wrong password {i}");
        (await SignInAsync("jeff.j", Password)).Context.Response.StatusCode.ShouldBe(401, "locked: the right password is refused too");

        var (locked, end) = await WithUsersAsync(async users =>
        {
            var user = (await users.FindByIdAsync(person.ToString()))!;
            return (await users.IsLockedOutAsync(user), user.LockoutEnd);
        });
        locked.ShouldBeTrue();
        end.ShouldNotBeNull().ShouldBe(DateTimeOffset.UtcNow.AddMinutes(15), TimeSpan.FromMinutes(1));

        await SetLockoutEndAsync(person, DateTimeOffset.UtcNow.AddSeconds(-1));
        Task<int> FailedCountAsync() => WithUsersAsync(async users => (await users.FindByIdAsync(person.ToString()))!.AccessFailedCount);
        (await SignInAsync("jeff.j", "not-the-password-4471")).Context.Response.StatusCode.ShouldBe(401);
        (await FailedCountAsync()).ShouldBe(1, "control: a wrong password after the lock counts");
        (await SignInAsync("jeff.j", Password)).Context.Response.StatusCode.ShouldBe(204, "the lock has ended");
        (await FailedCountAsync()).ShouldBe(0, "the right password clears the count");
    }

    /// <summary>Wrong passwords sent at once each count, rather than racing over one count: ten from ten addresses lock the login.</summary>
    [Fact]
    public async Task wrong_passwords_sent_at_once_all_count()
    {
        var person = Guid.NewGuid();
        await PasswordLogins.CreateAsync(f, person, "jeff.j", Password);

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => SignInAsync("jeff.j", "not-the-password-4471")));

        results.ShouldAllBe(r => r.Context.Response.StatusCode == 401);
        (await WithUsersAsync(async users => await users.IsLockedOutAsync((await users.FindByIdAsync(person.ToString()))!)))
            .ShouldBeTrue("ten wrong tries at once lock the login");
    }

    /// <summary>
    /// Review Focus 2: a stranger's wrong guesses lock the password, not the person. The passkey route is called directly with a
    /// ceremony that verifies for that login (a request cannot run a WebAuthn ceremony here), and an <see cref="HttpContext"/> on the
    /// accessor so the cookie is issued: 204 and a cookie, non-persistent as the passkey sign-in's has always been.
    /// </summary>
    [Fact]
    public async Task a_passkey_signs_in_while_the_password_is_locked()
    {
        var person = Guid.NewGuid();
        await PasswordLogins.CreateAsync(f, person, "jeff.j", Password);
        await SetLockoutEndAsync(person, DateTimeOffset.UtcNow.AddHours(1));

        await using var scope = f.Host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
        var user = (await users.FindByIdAsync(person.ToString()))!;
        (await users.IsLockedOutAsync(user)).ShouldBeTrue("control: the password is locked");

        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        accessor.HttpContext = context;
        try
        {
            var ceremony = new AuthCallerTests.FakeCeremony(scope.ServiceProvider, PasskeyAttestationResult.Fail(new PasskeyException("unused")))
            {
                Assertion = () => Task.FromResult(PasskeyAssertionResult.Success(AuthCallerTests.FakePasskey(), user)),
            };
            var cmd = new CompletePasskeySignIn(JsonDocument.Parse("""{"id":"fake"}""").RootElement);

            var status = await PasskeySignInEndpoint.Post(cmd, ceremony, scope.ServiceProvider.GetRequiredService<Marten.IQuerySession>(), scope.ServiceProvider.GetRequiredService<Marten.IDocumentStore>(), context, scope.ServiceProvider.GetRequiredService<ILogger<CompletePasskeySignIn>>(), f.Clock, CancellationToken.None);

            status.ShouldBe(204);
            var cookie = AuthCookie(context.Response.Headers.SetCookie).ShouldNotBeNull();
            cookie.ShouldNotContain("expires=", Case.Insensitive, "a session cookie");
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    /// <summary>
    /// Ten tries a minute from one address, then the titled 429; another address has its own ten. A request with no address shares one
    /// budget with every other such request: it is limited too. Two of the ten are registrations with a bad invite: the password routes
    /// share one budget.
    /// </summary>
    [Fact]
    public async Task the_eleventh_attempt_in_a_minute_from_one_address_is_429()
    {
        await PasswordLogins.CreateAsync(f, Guid.NewGuid(), "jeff.j", Password);

        foreach (var (why, from) in new[] { ("one address", TestAddresses.Next()), ("no address", (IPAddress?)null) })
        {
            for (var i = 1; i <= 10; i++)
                if (i is 4 or 8)
                    (await BadRegistrationAsync(from)).Context.Response.StatusCode.ShouldBe(403, $"{why}: try {i}, a registration");
                else
                    (await SignInAsync("jeff.j", "not-the-password-4471", from)).Context.Response.StatusCode.ShouldBe(401, $"{why}: try {i}");

            var eleventh = await SignInAsync("jeff.j", Password, from);
            eleventh.Context.Response.StatusCode.ShouldBe(429, why);
            eleventh.Context.Response.ContentType.ShouldStartWith(ProblemBodies.ContentType, customMessage: why);
            (await TitleAsync(eleventh)).ShouldBe(SignInRules.TooManyTitle, why);
        }

        (await SignInAsync("jeff.j", "not-the-password-4471")).Context.Response.StatusCode.ShouldBe(401, "another address has its own budget");
    }

    /// <summary>A password hasher that counts the verifications it is asked for.</summary>
    private sealed class CountingHasher(IPasswordHasher<MeshsteadUser> inner) : IPasswordHasher<MeshsteadUser>
    {
        public int Verifications { get; private set; }

        public string HashPassword(MeshsteadUser user, string password) => inner.HashPassword(user, password);

        public PasswordVerificationResult VerifyHashedPassword(MeshsteadUser user, string hashedPassword, string providedPassword)
        {
            Verifications++;
            return inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
        }
    }

    /// <summary>
    /// Every failing sign-in does the same work, so its time says nothing about the account: one hash verification each, for a name nobody
    /// has, a wrong password, a locked login (with the right password) and a login with no password. Called directly, with the counting hasher
    /// on the scope's user manager.
    /// </summary>
    [Fact]
    public async Task the_failing_paths_do_one_hash_each()
    {
        var locked = Guid.NewGuid();
        await PasswordLogins.CreateAsync(f, Guid.NewGuid(), "jeff.j", Password);
        await PasswordLogins.CreateAsync(f, locked, "locked.one", Password);
        await SetLockoutEndAsync(locked, DateTimeOffset.UtcNow.AddHours(1));
        var hashless = Guid.NewGuid();
        await WithUsersAsync(async users =>
            (await users.CreateAsync(new MeshsteadUser { Id = hashless, PersonId = hashless, UserName = "no.hash" })).Succeeded.ShouldBeTrue());

        foreach (var (why, name, password) in new[]
                 {
                     ("an unknown name", "nobody.here", Password), ("a wrong password", "jeff.j", "not-the-password-4471"),
                     ("a locked login", "locked.one", Password), ("a login with no password", "no.hash", Password),
                 })
        {
            await using var scope = f.Host.Services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
            var counter = new CountingHasher(users.PasswordHasher);
            users.PasswordHasher = counter;

            var result = await PasswordSignInEndpoint.Post(new PasswordSignIn(name, password), users,
                scope.ServiceProvider.GetRequiredService<IdentityDb>(), scope.ServiceProvider.GetRequiredService<SignInManager<MeshsteadUser>>(), scope.ServiceProvider.GetRequiredService<Marten.IQuerySession>(), scope.ServiceProvider.GetRequiredService<Marten.IDocumentStore>(), new DefaultHttpContext { RequestServices = scope.ServiceProvider }, f.Clock, CancellationToken.None);

            result.ShouldBeAssignableTo<IStatusCodeHttpResult>().ShouldNotBeNull(why).StatusCode.ShouldBe(401, why);
            counter.Verifications.ShouldBe(1, why);
        }
    }

    [Fact]
    public async Task verified_email_signs_in_with_password_and_unverified_email_is_refused()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var verifiedMember = await f.AddPersonAsync(setup.PersonId, "Verified");
        var unverifiedMember = await f.AddPersonAsync(setup.PersonId, "Unverified");

        var ip = TestAddresses.Next();
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = ip);
            s.Post.Json(new CompletePasswordRegistration(verifiedMember.InviteCode, "verified.user", Password))
                .ToUrl("/api/auth/password/register");
            s.StatusCodeShouldBe(204);
        });
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = ip);
            s.Post.Json(new CompletePasswordRegistration(unverifiedMember.InviteCode, "unverified.user", Password))
                .ToUrl("/api/auth/password/register");
            s.StatusCodeShouldBe(204);
        });

        await using (var session = f.Host.Services.GetRequiredService<Marten.IDocumentStore>().LightweightSession())
        {
            var vp = (await session.LoadAsync<Meshstead.Orgs.Person>(verifiedMember.PersonId))!;
            vp.Email = "verified@example.test";
            vp.EmailVerifiedAt = f.Clock.GetUtcNow();
            session.Store(vp);

            var up = (await session.LoadAsync<Meshstead.Orgs.Person>(unverifiedMember.PersonId))!;
            up.Email = "unverified@example.test";
            up.EmailVerifiedAt = null;
            session.Store(up);

            await session.SaveChangesAsync();
        }

        // Verified email signs in (trimmed, case-insensitive)
        var ok = await SignInAsync("  VERIFIED@EXAMPLE.TEST ", Password);
        ok.Context.Response.StatusCode.ShouldBe(204);
        AuthCookie(ok).ShouldNotBeNull();

        // Unverified email is refused with the same 401
        var unverified = await SignInAsync("unverified@example.test", Password);
        unverified.Context.Response.StatusCode.ShouldBe(401);
        (await TitleAsync(unverified)).ShouldBe(SignInRules.SignInFailedTitle);
    }
}
