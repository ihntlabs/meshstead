using System.Text.Json;
using Meshstead.Messages;
using Meshstead.Orgs;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The org's workspace network switch, the rules that are not stories of the org: where the cut message runs, and a body that does not
/// say. The stories are <see cref="Specs.WorkspaceNetworkSpecs"/>.
/// </summary>
[Collection("meshstead")]
public class WorkspaceNetworkTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>The cut has its own durable queue, one message at a time, so it waits behind no tool call: routed by type, read on the live runtime.</summary>
    [Fact]
    public void the_cut_message_goes_to_the_egress_queue()
    {
        var runtime = f.Host.GetRuntime();
        runtime.RoutingFor(typeof(WorkspaceNetworkTurnedOff)).RouteForPublish(new WorkspaceNetworkTurnedOff(Guid.NewGuid()), null)
            .ShouldHaveSingleItem().Destination!.ToString().ShouldBe("local://egress/");
        var queue = runtime.Endpoints.EndpointFor(new Uri("local://egress/")).ShouldNotBeNull();
        queue.Mode.ShouldBe(EndpointMode.Durable);
        queue.MaxDegreeOfParallelism.ShouldBe(1);
    }

    /// <summary>
    /// A body that does not say which way is a 400 with one plain sentence, and changes nothing: a missing value must never read as
    /// "off", which would cut every open connection. Each body is tried against an org with network on.
    /// </summary>
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"on": null}""")]
    public async Task a_body_that_does_not_say_is_refused_and_changes_nothing(string body)
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var orgId = await f.OrgOfAsync(admin);

        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(JsonDocument.Parse(body).RootElement).ToUrl("/api/admin/workspace-network");
            s.StatusCodeShouldBe(400);
        });

        JsonDocument.Parse(await r.ReadAsTextAsync()).RootElement.GetProperty("title").GetString().ShouldBe("Say whether workspace network is on.");
        await using var q = f.Query();
        (await q.LoadAsync<Organization>(orgId)).ShouldNotBeNull().WorkspaceNetworkOff.ShouldBeFalse();
    }

    [Fact]
    public async Task allowlist_mode_saves_normalized_presets_and_hosts_and_enforces_policy()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var orgId = await f.OrgOfAsync(admin);
        await f.CreateAgentAsync(admin);
        var roomId = await f.PrivateRoomAsync(admin);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                mode = "allowlist",
                presets = new[] { "packages", "github" },
                allowedHosts = new[] { "API.OpenAI.com", "*.custom-tool.example" },
            }).ToUrl("/api/admin/workspace-network");
            s.StatusCodeShouldBe(204);
        });

        var getRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/sandbox");
            s.StatusCodeShouldBe(200);
        });

        var network = JsonDocument.Parse(await getRes.ReadAsTextAsync()).RootElement.GetProperty("network");
        network.GetProperty("on").GetBoolean().ShouldBeTrue();
        network.GetProperty("mode").GetString().ShouldBe("allowlist");
        network.GetProperty("presets").EnumerateArray().Select(x => x.GetString()).ShouldBe(["packages", "github"]);
        network.GetProperty("allowedHosts").EnumerateArray().Select(x => x.GetString()).ShouldBe(["api.openai.com", "*.custom-tool.example"]);
        network.GetProperty("availablePresets").GetArrayLength().ShouldBe(3);

        var source = f.Host.Services.GetRequiredService<Meshstead.Tools.IEgressPolicySource>();
        var policy = await source.ReadAsync(new OrgId(orgId), new RoomId(roomId), CancellationToken.None);
        policy.OrgOn.ShouldBeTrue();
        policy.IsRestricted.ShouldBeTrue();
        policy.AllowsHost("pypi.org").ShouldBeTrue();
        policy.AllowsHost("api.github.com").ShouldBeTrue();
        policy.AllowsHost("api.openai.com").ShouldBeTrue();
        policy.AllowsHost("sub.custom-tool.example").ShouldBeTrue();
        policy.AllowsHost("evil.example.org").ShouldBeFalse();

        // Switch back to full mode
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { mode = "full" }).ToUrl("/api/admin/workspace-network");
            s.StatusCodeShouldBe(204);
        });

        var fullPolicy = await source.ReadAsync(new OrgId(orgId), new RoomId(roomId), CancellationToken.None);
        fullPolicy.ShouldBe(new Meshstead.Tools.EgressPolicy(true));
    }

    [Theory]
    [InlineData("""{"mode": "invalid"}""")]
    [InlineData("""{"mode": "allowlist", "presets": ["no-such-preset"]}""")]
    [InlineData("""{"mode": "allowlist", "allowedHosts": ["*.com"]}""")]
    [InlineData("""{"mode": "allowlist", "allowedHosts": ["https://github.com"]}""")]
    [InlineData("""{"mode": "allowlist", "allowedHosts": ["1.2.3.4"]}""")]
    public async Task invalid_allowlist_settings_return_400_and_leave_org_unchanged(string body)
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var orgId = await f.OrgOfAsync(admin);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(JsonDocument.Parse(body).RootElement).ToUrl("/api/admin/workspace-network");
            s.StatusCodeShouldBe(400);
        });

        await using var q = f.Query();
        var org = (await q.LoadAsync<Organization>(orgId)).ShouldNotBeNull();
        org.WorkspaceNetworkOff.ShouldBeFalse();
        org.WorkspaceNetworkRestricted.ShouldBeFalse();
    }

    [Fact]
    public async Task private_workspace_egress_defaults_to_open_internet_with_allowlist_opt_in()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var orgId = await f.OrgOfAsync(admin);
        await f.CreateAgentAsync(admin);
        var roomId = await f.PrivateRoomAsync(admin);

        var source = f.Host.Services.GetRequiredService<Meshstead.Tools.IEgressPolicySource>();
        var policy = await source.ReadAsync(new OrgId(orgId), new RoomId(roomId), CancellationToken.None);
        policy.OrgOn.ShouldBeTrue();
        policy.IsRestricted.ShouldBeFalse();

        // Any public HTTPS host is admitted by EgressDecision (allow-lists are strictly opt-in);
        // the SSRF floor in GuardedConnector/GuardFloor remains active for private/loopback IPs.
        var key = Meshstead.Sandbox.Protocol.WorkspaceKey.ForPerson(admin, "jules");
        Meshstead.Tools.EgressDecision.Decide(
            new Meshstead.Tools.EgressAsk(key, Meshstead.Sandbox.Protocol.EgressKind.Connect, "api.example.org", 443, false, false, 0),
            policy,
            maxOpen: 8,
            new HashSet<(string, int)>()).ShouldBeNull();

        Meshstead.Tools.GuardFloor.None.Refuses(System.Net.IPAddress.Loopback).ShouldBeTrue();
        Meshstead.Tools.GuardFloor.None.Refuses(System.Net.IPAddress.Parse("169.254.169.254")).ShouldBeTrue();
        Meshstead.Tools.UrlGuard.IsPublic(System.Net.IPAddress.Parse("10.0.0.1")).ShouldBeFalse();
        Meshstead.Tools.UrlGuard.IsPublic(System.Net.IPAddress.Parse("93.184.216.34")).ShouldBeTrue();
    }
}
