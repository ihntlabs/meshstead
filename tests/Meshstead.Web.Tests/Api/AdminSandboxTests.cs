using System.Text.Json;

namespace Meshstead.Web.Tests.Api;

/// <summary>The sandbox's state for an admin: set up, reachable, image present — never its address or its token.</summary>
[Collection("meshstead")]
public class AdminSandboxTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record Sandbox(bool Configured, bool Reachable, bool ImagePresent, IReadOnlyList<string> Warnings, string? Problem,
        NetworkState Network);

    private sealed record NetworkState(bool On, DateTimeOffset? Since, string? ByName);

    private async Task<Sandbox> SandboxAsync(Guid person)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url("/api/admin/sandbox"); });
        return JsonSerializer.Deserialize<Sandbox>(await r.ReadAsTextAsync(), Web)!;
    }

    [Fact]
    public async Task an_admin_sees_connected()
    {
        var fam = await f.FamilyAsync();
        var view = await SandboxAsync(fam.Jeff);
        view.Configured.ShouldBeTrue();
        view.Reachable.ShouldBeTrue();
        view.ImagePresent.ShouldBeTrue();
        view.Warnings.ShouldBeEmpty();
        view.Problem.ShouldBeNull();
    }

    [Fact]
    public async Task a_member_is_refused()
    {
        var fam = await f.FamilyAsync();
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url("/api/admin/sandbox"); s.StatusCodeShouldBe(403); });
    }

    [Fact]
    public async Task a_sandbox_that_is_down_is_reported_not_thrown()
    {
        var fam = await f.FamilyAsync();
        f.Sandbox.Down = true;

        var view = await SandboxAsync(fam.Jeff);
        view.Configured.ShouldBeTrue();
        view.Reachable.ShouldBeFalse();
        view.ImagePresent.ShouldBeFalse();
        view.Warnings.ShouldBeEmpty();
        view.Problem.ShouldBe("The sandbox can't be reached.");
    }

    [Fact]
    public async Task the_answer_never_carries_the_address_or_the_token()
    {
        var fam = await f.FamilyAsync();
        var r = await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/sandbox"); });
        var body = await r.ReadAsTextAsync();

        body.ShouldNotContain("sandbox.test");
        body.ShouldNotContain("test-sandbox-token");
    }

    /// <summary>
    /// The view says whether the org's workspace network is on, and since when and by whom it was last turned on or off: nothing for an
    /// org that never had it touched, and the admin's display name and the time of the latest change after that. Answered while the
    /// sandbox is down too (the switch is the org's).
    /// </summary>
    [Fact]
    public async Task the_sandbox_view_says_whether_network_is_on()
    {
        var admin = (await f.SetupOrgAsync("Admin Person")).PersonId;
        async Task PutAsync(bool on) =>
            await f.Host.Scenario(s => { s.AsPerson(admin); s.Put.Json(new { on }).ToUrl("/api/admin/workspace-network"); s.StatusCodeShouldBe(204); });

        (await SandboxAsync(admin)).Network.ShouldBe(new NetworkState(true, null, null));

        var offAt = f.Clock.GetUtcNow();
        await PutAsync(false);
        f.Sandbox.Down = true;
        var off = (await SandboxAsync(admin)).Network;
        off.On.ShouldBeFalse();
        off.ByName.ShouldBe("Admin Person");
        off.Since.ShouldNotBeNull().ShouldBeInRange(offAt, f.Clock.GetUtcNow());

        f.Clock.Advance(TimeSpan.FromMinutes(5));
        var onAt = f.Clock.GetUtcNow();
        await PutAsync(true);
        var on = (await SandboxAsync(admin)).Network;
        on.On.ShouldBeTrue();
        on.ByName.ShouldBe("Admin Person");
        on.Since.ShouldNotBeNull().ShouldBeInRange(onAt, f.Clock.GetUtcNow());
    }
}
