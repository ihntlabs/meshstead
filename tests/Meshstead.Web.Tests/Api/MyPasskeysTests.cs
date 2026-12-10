using System.Buffers.Text;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class MyPasskeysTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<T> WithUsersAsync<T>(Func<UserManager<MeshsteadUser>, Task<T>> act)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        return await act(scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>());
    }

    private Task CreatePasskeyLoginAsync(Guid person, params UserPasskeyInfo[] passkeys) =>
        WithUsersAsync(async users =>
        {
            var user = new MeshsteadUser { Id = person, PersonId = person, UserName = person.ToString("N") };
            (await users.CreateAsync(user)).Succeeded.ShouldBeTrue();
            foreach (var pk in passkeys)
                (await users.AddOrUpdatePasskeyAsync(user, pk)).Succeeded.ShouldBeTrue();
            return true;
        });

    private static UserPasskeyInfo MakePasskey(byte idByte, DateTimeOffset createdAt, string? name = null) =>
        new([idByte, 2, 3], [4, 5, 6], createdAt, 0, ["internal"], isUserVerified: true, isBackupEligible: false, isBackedUp: true, [7], [8])
        {
            Name = name,
        };

    private static async Task<string?> TitleAsync(IScenarioResult r)
    {
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.GetProperty("title").GetString();
    }

    [Fact]
    public async Task list_returns_passkeys_sorted_by_created_at_and_can_remove_last()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        var t1 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
        await CreatePasskeyLoginAsync(
            amanda.PersonId,
            MakePasskey(20, t2, "Laptop"),
            MakePasskey(10, t1, "Phone"));

        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(amanda.PersonId);
            s.Get.Url("/api/me/passkeys");
            s.StatusCodeShouldBe(200);
        });

        var body = (await r.ReadAsJsonAsync<MyPasskeysResponse>()).ShouldNotBeNull();
        body.CanRemoveLast.ShouldBeFalse();
        body.Passkeys.Count.ShouldBe(2);
        body.Passkeys[0].Name.ShouldBe("Phone");
        body.Passkeys[0].Id.ShouldBe(Base64Url.EncodeToString([10, 2, 3]));
        body.Passkeys[0].IsBackedUp.ShouldBeTrue();
        body.Passkeys[1].Name.ShouldBe("Laptop");

        // Adding a password makes CanRemoveLast true.
        await WithUsersAsync(async users =>
        {
            var login = (await users.FindByIdAsync(amanda.PersonId.ToString()))!;
            login.PasswordHash = users.PasswordHasher.HashPassword(login, "correct horse battery");
            return (await users.UpdateAsync(login)).Succeeded;
        });

        var r2 = await f.Host.Scenario(s =>
        {
            s.AsPerson(amanda.PersonId);
            s.Get.Url("/api/me/passkeys");
            s.StatusCodeShouldBe(200);
        });
        (await r2.ReadAsJsonAsync<MyPasskeysResponse>()).ShouldNotBeNull().CanRemoveLast.ShouldBeTrue();
    }

    [Fact]
    public async Task options_include_exclude_credentials_and_require_recent_signin_and_local_auth()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        var existing = MakePasskey(42, DateTimeOffset.UtcNow);
        await CreatePasskeyLoginAsync(amanda.PersonId, existing);
        var now = f.Clock.GetUtcNow();

        // Stale sign-in -> 403
        var stale = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.AsPerson(amanda.PersonId);
            s.WithRequestHeader(TestAuthHandler.SignedInAtHeader, now.AddMinutes(-11).ToString("O", CultureInfo.InvariantCulture));
            s.Post.Url("/api/me/passkeys/options");
            s.IgnoreStatusCode();
        });
        stale.Context.Response.StatusCode.ShouldBe(403);
        (await TitleAsync(stale)).ShouldBe(SignInRules.NotRecentReverifyTitle);

        // Recent sign-in -> 200 with excludeCredentials containing existing credential ID
        var ok = await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.AsPerson(amanda.PersonId);
            s.WithRequestHeader(TestAuthHandler.SignedInAtHeader, now.AddMinutes(-1).ToString("O", CultureInfo.InvariantCulture));
            s.Post.Url("/api/me/passkeys/options");
            s.StatusCodeShouldBe(200);
        });
        using var doc = JsonDocument.Parse(await ok.ReadAsTextAsync());
        var expectedId = Base64Url.EncodeToString(existing.CredentialId);
        doc.RootElement.TryGetProperty("excludeCredentials", out var excluded).ShouldBeTrue();
        excluded.EnumerateArray()
            .Select(e => e.GetProperty("id").GetString())
            .ShouldContain(expectedId);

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
            s.AsPerson(amanda.PersonId);
            s.WithRequestHeader(TestAuthHandler.SignedInAtHeader, now.ToString("O", CultureInfo.InvariantCulture));
            s.Post.Url("/api/me/passkeys/options");
            s.StatusCodeShouldBe(403);
        });
    }

    [Fact]
    public async Task add_second_passkey_stores_with_trimmed_name_and_rejects_wrong_account()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        await CreatePasskeyLoginAsync(amanda.PersonId, MakePasskey(1, DateTimeOffset.UtcNow, "First"));

        await using var scope = f.Host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
        var login = (await users.FindByIdAsync(amanda.PersonId.ToString()))!;
        var orgId = (await scope.ServiceProvider.GetRequiredService<IQuerySession>().LoadAsync<Person>(amanda.PersonId))!.OrgId;
        var person = new Person { Id = amanda.PersonId, OrgId = orgId, DisplayName = "Amanda" };
        var cmd = new AddMyPasskey(JsonDocument.Parse("""{"id":"fake"}""").RootElement, "  YubiKey 5  ");

        // Wrong account -> 403
        var wrongCeremony = new AuthCallerTests.FakeCeremony(
            scope.ServiceProvider,
            PasskeyAttestationResult.Success(MakePasskey(2, DateTimeOffset.UtcNow), new PasskeyUserEntity { Id = Guid.NewGuid().ToString(), Name = "x", DisplayName = "x" }));
        var (wrongProblem, _) = await AddMyPasskeyEndpoint.ValidateAsync(cmd, person, wrongCeremony);
        wrongProblem.Status.ShouldBe(403);
        wrongProblem.Title.ShouldBe(SignInRules.PasskeyWrongAccountTitle);

        // Right account -> stores 2nd passkey with trimmed name
        var newPasskey = MakePasskey(2, DateTimeOffset.UtcNow);
        var okCeremony = new AuthCallerTests.FakeCeremony(
            scope.ServiceProvider,
            PasskeyAttestationResult.Success(newPasskey, new PasskeyUserEntity { Id = amanda.PersonId.ToString(), Name = "Amanda", DisplayName = "Amanda" }));
        var (okProblem, verified) = await AddMyPasskeyEndpoint.ValidateAsync(cmd, person, okCeremony);
        okProblem.Status.ShouldBeNull();
        verified.ShouldNotBeNull();

        var result = await AddMyPasskeyEndpoint.Post(cmd, person, login, verified, users);
        result.ShouldBeOfType<Microsoft.AspNetCore.Http.HttpResults.Created<PasskeySummary>>();

        var all = await users.GetPasskeysAsync(login);
        all.Count.ShouldBe(2);
        all.Single(p => p.CredentialId.SequenceEqual(newPasskey.CredentialId)).Name.ShouldBe("YubiKey 5");
    }

    [Fact]
    public async Task rename_passkey_validates_name_and_updates_label()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        var pk = MakePasskey(15, DateTimeOffset.UtcNow, "Old");
        await CreatePasskeyLoginAsync(amanda.PersonId, pk);
        var encodedId = Base64Url.EncodeToString(pk.CredentialId);

        // Invalid name -> 400
        await f.Host.Scenario(s =>
        {
            s.AsPerson(amanda.PersonId);
            s.Put.Json(new { name = "   " }).ToUrl($"/api/me/passkeys/{encodedId}");
            s.StatusCodeShouldBe(400);
        });

        // Unknown id -> 404
        await f.Host.Scenario(s =>
        {
            s.AsPerson(amanda.PersonId);
            s.Put.Json(new { name = "New" }).ToUrl($"/api/me/passkeys/{Base64Url.EncodeToString([99, 99])}");
            s.StatusCodeShouldBe(404);
        });

        // Valid rename -> 200
        var ok = await f.Host.Scenario(s =>
        {
            s.AsPerson(amanda.PersonId);
            s.Put.Json(new { name = "  Work MacBook  " }).ToUrl($"/api/me/passkeys/{encodedId}");
            s.StatusCodeShouldBe(200);
        });
        var summary = (await ok.ReadAsJsonAsync<PasskeySummary>()).ShouldNotBeNull();
        summary.Name.ShouldBe("Work MacBook");
    }

    [Fact]
    public async Task delete_passkey_guards_last_method_and_recent_signin_and_rolls_back_on_concurrency_conflict()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        var pk1 = MakePasskey(31, DateTimeOffset.UtcNow.AddMinutes(-10), "One");
        var pk2 = MakePasskey(32, DateTimeOffset.UtcNow.AddMinutes(-5), "Two");
        await CreatePasskeyLoginAsync(amanda.PersonId, pk1);
        var id1 = Base64Url.EncodeToString(pk1.CredentialId);
        var id2 = Base64Url.EncodeToString(pk2.CredentialId);
        var now = f.Clock.GetUtcNow();

        // Stale sign-in -> 403
        var stale = await f.Host.Scenario(s =>
        {
            s.AsPerson(amanda.PersonId);
            s.WithRequestHeader(TestAuthHandler.SignedInAtHeader, now.AddMinutes(-11).ToString("O", CultureInfo.InvariantCulture));
            s.Delete.Url($"/api/me/passkeys/{id1}");
            s.IgnoreStatusCode();
        });
        stale.Context.Response.StatusCode.ShouldBe(403);
        (await TitleAsync(stale)).ShouldBe(SignInRules.NotRecentReverifyTitle);

        // Last sign-in method -> 409
        var last = await f.Host.Scenario(s =>
        {
            s.AsPerson(amanda.PersonId);
            s.WithRequestHeader(TestAuthHandler.SignedInAtHeader, now.ToString("O", CultureInfo.InvariantCulture));
            s.Delete.Url($"/api/me/passkeys/{id1}");
            s.IgnoreStatusCode();
        });
        last.Context.Response.StatusCode.ShouldBe(409);
        (await TitleAsync(last)).ShouldBe(SignInRules.LastSignInMethodTitle);

        // Add 2nd passkey so deleting pk1 is allowed, then test ConcurrencyStamp conflict rollback!
        await WithUsersAsync(async users =>
        {
            var login = (await users.FindByIdAsync(amanda.PersonId.ToString()))!;
            return (await users.AddOrUpdatePasskeyAsync(login, pk2)).Succeeded;
        });

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
            var db = scope.ServiceProvider.GetRequiredService<IdentityDb>();
            var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
            var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
            var signIn = scope.ServiceProvider.GetRequiredService<SignInManager<MeshsteadUser>>();
            var connections = scope.ServiceProvider.GetRequiredService<Meshstead.Web.Chat.ConnectionRegistry>();

            var login = (await users.FindByIdAsync(amanda.PersonId.ToString()))!;
            // Simulate concurrent update in DB so login.ConcurrencyStamp is stale.
            await db.Users.Where(u => u.Id == amanda.PersonId)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.ConcurrencyStamp, Guid.NewGuid().ToString()));

            var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
            var ctx = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(TestAuthHandler.PersonClaim, amanda.PersonId.ToString())], TestAuthHandler.SchemeName));
            var authResult = Microsoft.AspNetCore.Authentication.AuthenticateResult.Success(
                new Microsoft.AspNetCore.Authentication.AuthenticationTicket(ctx.User, SignIns.PropertiesNow(f.Clock), TestAuthHandler.SchemeName));
            ctx.Features.Set<Microsoft.AspNetCore.Authentication.IAuthenticateResultFeature>(new FakeAuthFeature(authResult));
            accessor.HttpContext = ctx;
            try
            {
                var orgId = (await session.LoadAsync<Person>(amanda.PersonId))!.OrgId;
                var caller = new Person { Id = amanda.PersonId, OrgId = orgId, DisplayName = "Amanda" };
                var conflictResult = await DeleteMyPasskeyEndpoint.Delete(
                    caller, id1, users, db, session, store, signIn, connections, ctx, f.Clock, CancellationToken.None);

                using var bodyStream = new MemoryStream();
                ctx.Response.Body = bodyStream;
                await conflictResult.ExecuteAsync(ctx);
                ctx.Response.StatusCode.ShouldBe(409);
            }
            finally
            {
                accessor.HttpContext = null;
            }
        }

        // Verify pk1 was rolled back and still exists!
        var remaining = await WithUsersAsync(async users =>
            await users.GetPasskeysAsync((await users.FindByIdAsync(amanda.PersonId.ToString()))!));
        remaining.Count.ShouldBe(2);

        // Normal delete of pk2 succeeds (204)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(amanda.PersonId);
            s.WithRequestHeader(TestAuthHandler.SignedInAtHeader, now.ToString("O", CultureInfo.InvariantCulture));
            s.Delete.Url($"/api/me/passkeys/{id2}");
            s.StatusCodeShouldBe(204);
        });
        var afterDelete = await WithUsersAsync(async users =>
            await users.GetPasskeysAsync((await users.FindByIdAsync(amanda.PersonId.ToString()))!));
        afterDelete.Count.ShouldBe(1);
    }

    private sealed class FakeAuthFeature(Microsoft.AspNetCore.Authentication.AuthenticateResult result)
        : Microsoft.AspNetCore.Authentication.IAuthenticateResultFeature
    {
        public Microsoft.AspNetCore.Authentication.AuthenticateResult? AuthenticateResult { get; set; } = result;
    }
}
