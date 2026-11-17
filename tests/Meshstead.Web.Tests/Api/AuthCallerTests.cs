using System.Text.Json;
using Meshstead.Identity;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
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
        var guest = (await f.AddPersonAsync(setup.PersonId, "Gus", OrgRole.Guest)).PersonId;

        foreach (var (who, id, name, role) in new[] { ("the admin", setup.PersonId, "Jeff", "Admin"), ("a member", member, "Amanda", "Member"), ("a guest", guest, "Gus", "Guest") })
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

    /// <summary>A sign-in manager whose attestation answers <paramref name="result"/> and records the credential it was handed.</summary>
    private sealed class FakeCeremony(IServiceProvider sp, PasskeyAttestationResult result) : SignInManager<MeshsteadUser>(
        sp.GetRequiredService<UserManager<MeshsteadUser>>(), sp.GetRequiredService<IHttpContextAccessor>(),
        sp.GetRequiredService<IUserClaimsPrincipalFactory<MeshsteadUser>>(), sp.GetRequiredService<IOptions<IdentityOptions>>(),
        sp.GetRequiredService<ILogger<SignInManager<MeshsteadUser>>>(), sp.GetRequiredService<IAuthenticationSchemeProvider>(),
        sp.GetRequiredService<IUserConfirmation<MeshsteadUser>>())
    {
        public string? Credential { get; private set; }

        public override Task<PasskeyAttestationResult> PerformPasskeyAttestationAsync(string credentialJson)
        {
            Credential = credentialJson;
            return Task.FromResult(result);
        }
    }

    /// <summary>Made-up passkey bytes: nothing here is a real credential.</summary>
    private static UserPasskeyInfo FakePasskey() =>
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

        var failing = new FakeCeremony(scope.ServiceProvider, PasskeyAttestationResult.Fail(new PasskeyException("fake reason")));
        var (unverified, unverifiedKey) = await PasskeyRegisterEndpoint.ValidateAsync(cmd, invite, failing);
        failing.Credential.ShouldBe("""{"id":"fake"}""", "the request's credential is what the ceremony is asked about");
        unverified.Status.ShouldBe(400);
        (await BodyAsync(unverified)).ShouldBe(await OldBodyAsync(Results.Problem(statusCode: 400, title: "The passkey could not be verified.", detail: "fake reason")));
        unverifiedKey.ShouldBeNull("a refusal hands on no passkey");

        var other = new FakeCeremony(scope.ServiceProvider, PasskeyAttestationResult.Success(FakePasskey(), EntityFor(Guid.NewGuid())));
        var (forSomeoneElse, otherKey) = await PasskeyRegisterEndpoint.ValidateAsync(cmd, invite, other);
        forSomeoneElse.Status.ShouldBe(403);
        (await BodyAsync(forSomeoneElse)).ShouldBe(await OldBodyAsync(Results.Problem(statusCode: 403, title: "This invite link isn't valid any more.")));
        otherKey.ShouldBeNull("a refusal hands on no passkey");

        var passkey = FakePasskey();
        var ours = new FakeCeremony(scope.ServiceProvider, PasskeyAttestationResult.Success(passkey, EntityFor(person.Id)));
        var (verified, handed) = await PasskeyRegisterEndpoint.ValidateAsync(cmd, invite, ours);
        verified.ShouldBeSameAs(WolverineContinue.NoProblems, "control: the invited person's own ceremony goes on");
        handed.ShouldBeSameAs(passkey, "the verified passkey is what the method stores");
    }
}
