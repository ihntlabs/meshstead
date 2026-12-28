using System.Text.Json;
using Meshstead.Identity;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wolverine.Http;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The caller arrives on the one signed-in route of Auth/Setup that Task 1.3 converted, <c>GET /api/me</c>, through the registration
/// in <c>Program.cs</c> (the caller middleware): the endpoint takes a <c>[NotBody] Person caller</c> and reads no principal. Without the
/// registration the chain builds the caller blank (<c>new Person()</c>: an empty id and name, role Member, in no org), so each person's
/// own id, name, role and org name are what show it ran. Then the registration's ceremony verdict, which moved into a
/// <c>ValidateAsync</c>: called directly, with a sign-in manager whose ceremony is faked (no passkey material), since a request cannot
/// run a WebAuthn ceremony here.
/// </summary>
[Collection("meshstead")]
public class AuthCallerTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task the_caller_arrives_on_me_and_is_the_signed_in_person()
    {
        var setup = await f.SetupOrgAsync("Jeff", "Johnsons");
        var member = (await f.AddPersonAsync(setup.PersonId, "Amanda")).PersonId;

        foreach (var (who, id, name, role) in new[] { ("the admin", setup.PersonId, "Jeff", "Admin"), ("a member", member, "Amanda", "Member") })
        {
            var r = await f.Host.Scenario(s => { s.AsPerson(id); s.Get.Url("/api/me"); });
            using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
            json.RootElement.GetProperty("personId").GetGuid().ShouldBe(id, who);
            json.RootElement.GetProperty("displayName").GetString().ShouldBe(name, who);
            json.RootElement.GetProperty("role").GetString().ShouldBe(role, who);
            json.RootElement.GetProperty("orgName").GetString().ShouldBe("Johnsons", $"{who}: the caller's own org");
        }

        // Nobody signed in: the fallback policy refuses before the endpoint (and the middleware) runs.
        await f.Host.Scenario(s => { s.Get.Url("/api/me"); s.StatusCodeShouldBe(401); });
    }

    /// <summary>
    /// A sign-in manager whose attestation answers <paramref name="result"/>, whose assertion answers <see cref="Assertion"/>, and which
    /// records the credential it was handed. <c>PasswordSignInTests</c> uses it too. Its user manager is the scope's unless
    /// <paramref name="users"/> names another.
    /// </summary>
    internal sealed class FakeCeremony(IServiceProvider sp, PasskeyAttestationResult result, UserManager<MeshsteadUser>? users = null) : SignInManager<MeshsteadUser>(
        users ?? sp.GetRequiredService<UserManager<MeshsteadUser>>(), sp.GetRequiredService<IHttpContextAccessor>(),
        sp.GetRequiredService<IUserClaimsPrincipalFactory<MeshsteadUser>>(), sp.GetRequiredService<IOptions<IdentityOptions>>(),
        sp.GetRequiredService<ILogger<SignInManager<MeshsteadUser>>>(), sp.GetRequiredService<IAuthenticationSchemeProvider>(),
        sp.GetRequiredService<IUserConfirmation<MeshsteadUser>>())
    {
        public string? Credential { get; private set; }

        /// <summary>What the sign-in's assertion answers: a result, or a failure thrown.</summary>
        public Func<Task<PasskeyAssertionResult<MeshsteadUser>>> Assertion { get; init; } =
            () => Task.FromResult(PasskeyAssertionResult.Fail<MeshsteadUser>(new PasskeyException("fake reason")));

        public override Task<PasskeyAttestationResult> PerformPasskeyAttestationAsync(string credentialJson)
        {
            Credential = credentialJson;
            return Task.FromResult(result);
        }

        public override Task<PasskeyAssertionResult<MeshsteadUser>> PerformPasskeyAssertionAsync(string credentialJson)
        {
            Credential = credentialJson;
            return Assertion();
        }
    }

    /// <summary>Made-up passkey bytes: nothing here is a real credential.</summary>
    internal static UserPasskeyInfo FakePasskey() =>
        new([1, 2, 3], [4, 5, 6], DateTimeOffset.UnixEpoch, 0, [], isUserVerified: true, isBackupEligible: false, isBackedUp: false, [7], [8]);

    private static PasskeyUserEntity EntityFor(Guid person) => new() { Id = person.ToString(), Name = "n", DisplayName = "n" };

    private async Task<string> BodyAsync(ProblemDetails problem) => (await ProblemWire.WriteAsync(f, problem)).Body;

    /// <summary>What <c>Results.Problem</c> wrote on origin/dev for the same refusal, with the test host's services.</summary>
    private async Task<string> OldBodyAsync(IResult result)
    {
        using var scope = f.Host.Services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        using var body = new MemoryStream();
        context.Response.Body = body;
        await result.ExecuteAsync(context);
        return System.Text.Encoding.UTF8.GetString(body.ToArray());
    }

    /// <summary>
    /// The registration's <c>ValidateAsync</c>: a ceremony Identity does not verify is the titled 400 with Identity's reason as its detail;
    /// one made for another person (options asked for with another invite) is the invite's 403; one for the invited person goes on,
    /// handing the method the verified passkey. The titles are origin/dev's literals, and the bytes are what <c>Results.Problem</c> wrote.
    /// </summary>
    [Fact]
    public async Task the_registration_ceremony_is_refused_unless_it_verified_for_the_invited_person()
    {
        using var scope = f.Host.Services.CreateScope();
        var person = new Person { Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), DisplayName = "Invited" };
        var invite = new UsableInvite(new Invite { Id = "fake-invite", PersonId = person.Id, ExpiresAt = DateTimeOffset.MaxValue }, person);
        var cmd = new CompletePasskeyRegistration("fake-invite", JsonDocument.Parse("""{"id":"fake"}""").RootElement);

        var querySession = scope.ServiceProvider.GetRequiredService<Marten.IQuerySession>();
        var failing = new FakeCeremony(scope.ServiceProvider, PasskeyAttestationResult.Fail(new PasskeyException("fake reason")));
        var (unverified, unverifiedKey) = await PasskeyRegisterEndpoint.ValidateAsync(cmd, invite, failing, querySession, CancellationToken.None);
        failing.Credential.ShouldBe("""{"id":"fake"}""", "the request's credential is what the ceremony is asked about");
        unverified.Status.ShouldBe(400);
        (await BodyAsync(unverified)).ShouldBe(await OldBodyAsync(Results.Problem(statusCode: 400, title: "The passkey could not be verified.", detail: "fake reason")));
        unverifiedKey.ShouldBeNull("a refusal hands on no passkey");

        var other = new FakeCeremony(scope.ServiceProvider, PasskeyAttestationResult.Success(FakePasskey(), EntityFor(Guid.NewGuid())));
        var (forSomeoneElse, otherKey) = await PasskeyRegisterEndpoint.ValidateAsync(cmd, invite, other, querySession, CancellationToken.None);
        forSomeoneElse.Status.ShouldBe(403);
        (await BodyAsync(forSomeoneElse)).ShouldBe(await OldBodyAsync(Results.Problem(statusCode: 403, title: "This invite link isn't valid any more.")));
        otherKey.ShouldBeNull("a refusal hands on no passkey");

        var passkey = FakePasskey();
        var ours = new FakeCeremony(scope.ServiceProvider, PasskeyAttestationResult.Success(passkey, EntityFor(person.Id)));
        var (verified, handed) = await PasskeyRegisterEndpoint.ValidateAsync(cmd, invite, ours, querySession, CancellationToken.None);
        verified.ShouldBeSameAs(WolverineContinue.NoProblems, "control: the invited person's own ceremony goes on");
        handed.ShouldBeSameAs(passkey, "the verified passkey is what the method stores");
    }

    /// <summary>
    /// The sign-in refuses what the assertion refuses: 401 for an assertion Identity does not verify (a result, not a throw) and 401 for a
    /// credential it throws on, logged. Called directly with a faked ceremony; at the wire, a request with the options' cookie sent back
    /// reaches the refused-result path too
    /// (<c>AuthWireTests.a_sign_in_with_a_ceremony_underway_but_a_credential_no_authenticator_made_is_an_empty_401</c>). A verified
    /// assertion signs in even while the password is locked (<c>PasswordSignInTests.a_passkey_signs_in_while_the_password_is_locked</c>).
    /// </summary>
    [Fact]
    public async Task the_sign_in_answers_the_ceremonys_status()
    {
        using var scope = f.Host.Services.CreateScope();
        var cmd = new CompletePasskeySignIn(JsonDocument.Parse("""{"id":"fake"}""").RootElement);
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<CompletePasskeySignIn>>();
        var none = PasskeyAttestationResult.Fail(new PasskeyException("unused"));

        var session = scope.ServiceProvider.GetRequiredService<Marten.IQuerySession>();
        var store = scope.ServiceProvider.GetRequiredService<Marten.IDocumentStore>();
        var httpContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var refused = new FakeCeremony(scope.ServiceProvider, none);
        (await PasskeySignInEndpoint.Post(cmd, refused, session, store, httpContext, logger, f.Clock, CancellationToken.None)).ShouldBe(401, "an assertion Identity does not verify");
        refused.Credential.ShouldBe("""{"id":"fake"}""", "the request's credential is what the ceremony is asked about");

        var throwing = new FakeCeremony(scope.ServiceProvider, none) { Assertion = () => throw new PasskeyException("fake reason") };
        (await PasskeySignInEndpoint.Post(cmd, throwing, session, store, httpContext, logger, f.Clock, CancellationToken.None)).ShouldBe(401, "a credential Identity throws on");
        f.Logs.Entries.ShouldContain(e => e.Contains("Passkey sign-in rejected.", StringComparison.Ordinal));
    }

    /// <summary>A user manager whose store of a passkey always fails, as Identity reports a failed write: a result, not a throw.</summary>
    private sealed class FailingPasskeyStore(IServiceProvider sp) : UserManager<MeshsteadUser>(
        sp.GetRequiredService<IUserStore<MeshsteadUser>>(), sp.GetRequiredService<IOptions<IdentityOptions>>(),
        sp.GetRequiredService<IPasswordHasher<MeshsteadUser>>(), sp.GetServices<IUserValidator<MeshsteadUser>>(),
        sp.GetServices<IPasswordValidator<MeshsteadUser>>(), sp.GetRequiredService<ILookupNormalizer>(),
        sp.GetRequiredService<IdentityErrorDescriber>(), sp, sp.GetRequiredService<ILogger<UserManager<MeshsteadUser>>>())
    {
        public override Task<IdentityResult> AddOrUpdatePasskeyAsync(MeshsteadUser user, UserPasskeyInfo passkey) =>
            Task.FromResult(IdentityResult.Failed(new IdentityError { Code = "fake", Description = "fake failure" }));
    }

    /// <summary>
    /// A verified assertion whose passkey cannot be stored again (its new sign count) is refused, as Identity's own passkey sign-in
    /// refuses it. The login is real and an <see cref="HttpContext"/> is on the accessor, so a sign-in that went on anyway would issue
    /// its cookie and answer 204.
    /// </summary>
    [Fact]
    public async Task a_passkey_that_cannot_be_stored_again_is_a_401()
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        var person = Guid.NewGuid();
        await PasswordLogins.CreateAsync(f, person, "jeff.j", "correct horse battery");
        var users = new FailingPasskeyStore(scope.ServiceProvider);
        var user = (await users.FindByIdAsync(person.ToString()))!;
        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        accessor.HttpContext = context;
        try
        {
            var ceremony = new FakeCeremony(scope.ServiceProvider, PasskeyAttestationResult.Fail(new PasskeyException("unused")), users)
            {
                Assertion = () => Task.FromResult(PasskeyAssertionResult.Success(FakePasskey(), user)),
            };
            var cmd = new CompletePasskeySignIn(JsonDocument.Parse("""{"id":"fake"}""").RootElement);

            (await PasskeySignInEndpoint.Post(cmd, ceremony, scope.ServiceProvider.GetRequiredService<Marten.IQuerySession>(), scope.ServiceProvider.GetRequiredService<Marten.IDocumentStore>(), context, scope.ServiceProvider.GetRequiredService<ILogger<CompletePasskeySignIn>>(), f.Clock, CancellationToken.None)).ShouldBe(401);
            context.Response.Headers.SetCookie.ShouldNotContain(c => c != null && c.StartsWith("meshstead.auth=", StringComparison.Ordinal));
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    /// <summary>
    /// Two registrations on one invite: the other claimed it after this one's gate read it, so this one's claim loses, the invite's 403,
    /// and no login or passkey is written. The person and invite are real and an <see cref="HttpContext"/> is on the accessor, so a
    /// registration that went on anyway would store the passkey, sign in and answer 204.
    /// </summary>
    [Fact]
    public async Task a_registration_on_an_invite_used_meanwhile_is_the_403_and_stores_nothing()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        Invite first, stale;
        Person person;
        await using (var q = f.Query())
        {
            first = (await q.LoadAsync<Invite>(Invite.HashCode(amanda.InviteCode)))!;
            stale = (await q.LoadAsync<Invite>(Invite.HashCode(amanda.InviteCode)))!;
            person = (await q.LoadAsync<Person>(amanda.PersonId))!;
        }
        (await Invites.ClaimAsync(store, first, DateTimeOffset.UtcNow, CancellationToken.None)).ShouldBeTrue("the other registration's claim");

        await using var scope = f.Host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        try
        {
            var cmd = new CompletePasskeyRegistration(amanda.InviteCode, JsonDocument.Parse("""{"id":"fake"}""").RootElement);
            await using var session = store.LightweightSession();
            var (r, outgoing) = await PasskeyRegisterEndpoint.Post(cmd, new UsableInvite(stale, person), FakePasskey(), store, session,
                scope.ServiceProvider.GetRequiredService<SignInManager<MeshsteadUser>>(), users,
                scope.ServiceProvider.GetRequiredService<Meshstead.Web.Chat.ConnectionRegistry>(),
                scope.ServiceProvider.GetRequiredService<PublicUrl>(), accessor.HttpContext,
                f.Clock, CancellationToken.None);

            r.ShouldBeOfType<ProblemHttpResult>().StatusCode.ShouldBe(403);
            outgoing.ShouldBeEmpty();
            (await users.FindByIdAsync(amanda.PersonId.ToString())).ShouldBeNull("no login, so no passkey");
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    /// <summary>A code that is blank is refused before the store is asked: no command runs for it. Control: a real code is looked up.</summary>
    [Fact]
    public async Task a_blank_invite_code_is_refused_without_a_read()
    {
        foreach (var code in new[] { null, "", "   " })
        {
            var reads = new QueryCounter();
            await using var q = f.Query();
            q.Logger = reads;
            var (refused, usable) = await Invites.GateAsync(q, code, DateTimeOffset.UtcNow, CancellationToken.None);
            refused.Status.ShouldBe(403, $"'{code}'");
            usable.ShouldBeNull();
            reads.Commands.ShouldBe(0, $"'{code}': nothing is read for a blank code");
        }

        var control = new QueryCounter();
        await using (var q = f.Query())
        {
            q.Logger = control;
            (await Invites.GateAsync(q, "no-such-invite", DateTimeOffset.UtcNow, CancellationToken.None)).Item1.Status.ShouldBe(403);
        }
        control.Commands.ShouldBe(1, "control: a code is looked up");
    }
}
