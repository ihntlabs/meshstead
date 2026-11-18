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
}
