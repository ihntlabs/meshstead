using System.Net;
using System.Text.Json;
using Meshstead.Tools;
using Meshstead.Web.Admin;
using Microsoft.Extensions.Options;

namespace Meshstead.Web.Tests.Api;

/// <summary>The sandbox's state for an admin: set up, reachable, image present — never its address or its token.</summary>
[Collection("meshstead")]
public class AdminSandboxTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record Sandbox(bool Configured, bool Reachable, bool ImagePresent, IReadOnlyList<string> Warnings, string? Problem);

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
        view.Warnings.ShouldBeEmpty("the test host's settings name the host's address (MeshsteadFixture.HostAddress)");
        view.Problem.ShouldBeNull();
    }

    [Fact]
    public async Task the_sandbox_view_warns_when_the_host_addresses_are_unset()
    {
        // The endpoint as the host calls it, with the floor as Meshstead:Egress builds it: unset, and (the control) set.
        // That the host's own floor reaches the endpoint is an_admin_sees_connected, whose settings set it.
        var options = Options.Create(new SandboxOptions { Url = "http://sandbox.test" });
        var unset = new GuardFloor([], new HashSet<IPAddress>());
        var set = new GuardFloor([], new HashSet<IPAddress> { IPAddress.Parse(MeshsteadFixture.HostAddress) });
        const string warning = "The address of the machine Meshstead runs on isn't set (MESHSTEAD_HOST_ADDRESSES), so workspaces can't be kept from reaching it by a public address. See the README.";

        (await AdminSandboxEndpoint.Get(options, f.Sandbox, unset, default)).Warnings.ShouldBe([warning]);
        (await AdminSandboxEndpoint.Get(options, f.Sandbox, set, default)).Warnings.ShouldBeEmpty();

        // The sandbox being down does not hide it.
        f.Sandbox.Down = true;
        (await AdminSandboxEndpoint.Get(options, f.Sandbox, unset, default)).Warnings.ShouldBe([warning]);
        (await AdminSandboxEndpoint.Get(options, f.Sandbox, set, default)).Warnings.ShouldBeEmpty();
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
}
