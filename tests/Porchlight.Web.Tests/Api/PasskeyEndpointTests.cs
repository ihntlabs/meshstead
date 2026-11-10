using System.Text.Json;
using Porchlight.Circles;

namespace Porchlight.Web.Tests.Api;

/// <summary>Everything except the cryptographic ceremony, which the end-to-end test covers.</summary>
[Collection("porchlight")]
public class PasskeyEndpointTests(PorchlightFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<IScenarioResult> RegisterOptions(string code, int expect) =>
        f.Host.Scenario(s =>
        {
            s.Post.Json(new { inviteCode = code }).ToUrl("/api/auth/passkey/register/options");
            s.StatusCodeShouldBe(expect);
        });

    private async Task EditInvite(string code, Action<Invite> change)
    {
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var invite = (await session.LoadAsync<Invite>(code))!;
        change(invite);
        session.Store(invite);
        await session.SaveChangesAsync();
    }

    [Fact]
    public async Task register_options_require_valid_invite()
    {
        var setup = await f.SetupCircleAsync();
        var used = await f.AddPersonAsync(setup.PersonId, "Amanda");
        var expired = await f.AddPersonAsync(setup.PersonId, "Gus");
        await EditInvite(used.InviteCode, i => i.UsedAt = DateTimeOffset.UtcNow);
        await EditInvite(expired.InviteCode, i => i.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1));

        await RegisterOptions("no-such-invite", 403);
        await RegisterOptions("", 403);
        await RegisterOptions(used.InviteCode, 403);
        await RegisterOptions(expired.InviteCode, 403);
    }

    [Fact]
    public async Task register_options_for_valid_invite_return_challenge()
    {
        var setup = await f.SetupCircleAsync();
        var result = await RegisterOptions(setup.InviteCode, 200);

        using var json = JsonDocument.Parse(await result.ReadAsTextAsync());
        json.RootElement.GetProperty("challenge").GetString().ShouldNotBeNullOrEmpty();
        json.RootElement.GetProperty("rp").GetProperty("id").GetString().ShouldBe("porchlight.test");
        json.RootElement.GetProperty("user").GetProperty("displayName").GetString().ShouldBe("Jeff");
    }

    [Fact]
    public async Task register_rejects_invalid_invite_before_any_ceremony()
    {
        var setup = await f.SetupCircleAsync();
        await EditInvite(setup.InviteCode, i => i.UsedAt = DateTimeOffset.UtcNow);
        await f.Host.Scenario(s =>
        {
            s.Post.Json(new { inviteCode = setup.InviteCode, credential = new { id = "x" } }).ToUrl("/api/auth/passkey/register");
            s.StatusCodeShouldBe(403);
        });
    }

    [Fact]
    public async Task signin_options_return_challenge()
    {
        await f.SetupCircleAsync();
        var result = await f.Host.Scenario(s => { s.Post.Url("/api/auth/passkey/signin/options"); s.StatusCodeShouldBe(200); });
        using var json = JsonDocument.Parse(await result.ReadAsTextAsync());
        json.RootElement.GetProperty("challenge").GetString().ShouldNotBeNullOrEmpty();
        json.RootElement.GetProperty("rpId").GetString().ShouldBe("porchlight.test");
    }

    [Fact]
    public async Task signin_with_garbage_credential_is_401()
    {
        await f.SetupCircleAsync();
        await f.Host.Scenario(s =>
        {
            s.Post.Json(new { credential = new { id = "x" } }).ToUrl("/api/auth/passkey/signin");
            s.StatusCodeShouldBe(401);
        });
    }

    [Fact]
    public async Task me_requires_auth()
    {
        await f.SetupCircleAsync();
        await f.Host.Scenario(s => { s.Get.Url("/api/me"); s.StatusCodeShouldBe(401); });
    }

    [Fact]
    public async Task me_returns_person()
    {
        var setup = await f.SetupCircleAsync("Jeff", "Johnsons");
        var result = await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Get.Url("/api/me"); });
        using var json = JsonDocument.Parse(await result.ReadAsTextAsync());
        json.RootElement.GetProperty("personId").GetGuid().ShouldBe(setup.PersonId);
        json.RootElement.GetProperty("displayName").GetString().ShouldBe("Jeff");
        json.RootElement.GetProperty("role").GetString().ShouldBe("Admin");
        json.RootElement.GetProperty("circleName").GetString().ShouldBe("Johnsons");
    }
}
