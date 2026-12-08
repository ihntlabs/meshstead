using System.Security.Claims;
using System.Text.Json;
using Marten;
using Meshstead.Orgs;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class PresenceTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public void registry_aggregates_multiple_tabs_and_isolates_orgs()
    {
        var registry = new ConnectionRegistry();
        var orgA = new OrgId(Guid.NewGuid());
        var orgB = new OrgId(Guid.NewGuid());
        var alice = new PersonId(Guid.NewGuid());
        var bob = new PersonId(Guid.NewGuid());

        var a1 = new FakeHubContext("a1");
        var a2 = new FakeHubContext("a2");
        var b1 = new FakeHubContext("b1");

        registry.Add(a1, alice);
        var first = registry.SetOrg("a1", orgA);
        first.ShouldNotBeNull();
        first!.Current.ShouldBe(PresenceStatus.Online);

        registry.Add(a2, alice);
        registry.SetOrg("a2", orgA).ShouldBeNull();

        // Hiding 1 of 2 tabs keeps Alice online.
        registry.SetVisibility("a1", false).ShouldBeNull();
        registry.PresenceInOrg(orgA).Single(p => p.PersonId == alice.Value).Status.ShouldBe(PresenceStatus.Online);

        // Hiding both tabs transitions Alice to away.
        var away = registry.SetVisibility("a2", false);
        away.ShouldNotBeNull();
        away!.Current.ShouldBe(PresenceStatus.Away);
        registry.PresenceInOrg(orgA).Single(p => p.PersonId == alice.Value).Status.ShouldBe(PresenceStatus.Away);

        // Removing one away tab keeps Alice away; removing the last transitions to offline.
        registry.Remove("a1").ShouldBeNull();
        var offline = registry.Remove("a2");
        offline.ShouldNotBeNull();
        offline!.Current.ShouldBe(PresenceStatus.Offline);
        registry.PresenceInOrg(orgA).ShouldBeEmpty();

        // Another org's presence never leaks into orgA.
        registry.Add(b1, bob);
        registry.SetOrg("b1", orgB);
        registry.PresenceInOrg(orgA).ShouldBeEmpty();
        registry.PresenceInOrg(orgB).Single(p => p.PersonId == bob.Value).Status.ShouldBe(PresenceStatus.Online);
    }

    [Fact]
    public async Task hub_delivers_presence_snapshot_and_org_scoped_transitions()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var otherOrgId = Guid.NewGuid();
        var outsider = Guid.NewGuid();
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(new Person { Id = outsider, OrgId = otherOrgId, DisplayName = "Outsider", Role = OrgRole.Admin });
            await session.SaveChangesAsync();
        }

        await using var adminHub = await HubClient.ConnectAsync(f, admin, includePresence: true);
        var initialSnap = await adminHub.WaitForAsync((n, _) => n == ChatHub.PresenceSnapshot);
        initialSnap.GetProperty("people").EnumerateArray().Select(p => p.GetProperty("personId").GetGuid()).ShouldContain(admin);

        await using var outsiderHub = await HubClient.ConnectAsync(f, outsider, includePresence: true);
        await outsiderHub.WaitForAsync((n, _) => n == ChatHub.PresenceSnapshot);

        await using var memberHub1 = await HubClient.ConnectAsync(f, member, includePresence: true);
        var memberSnap = await memberHub1.WaitForAsync((n, _) => n == ChatHub.PresenceSnapshot);
        var snapIds = memberSnap.GetProperty("people").EnumerateArray().Select(p => p.GetProperty("personId").GetGuid()).ToList();
        snapIds.ShouldContain(admin);
        snapIds.ShouldContain(member);
        snapIds.ShouldNotContain(outsider);

        var onlineEvent = await adminHub.WaitForAsync((n, p) =>
            n == ChatHub.PresenceChanged
            && p.GetProperty("personId").GetGuid() == member
            && p.GetProperty("status").GetString() == PresenceStatus.Online);
        onlineEvent.GetProperty("status").GetString().ShouldBe(PresenceStatus.Online);

        // Second tab for member: closing first tab does NOT mark member offline.
        await using (var memberHub2 = await HubClient.ConnectAsync(f, member, includePresence: true))
        {
            await memberHub2.WaitForAsync((n, _) => n == ChatHub.PresenceSnapshot);
            await memberHub1.Connection.InvokeAsync("SetVisibility", false);
            await memberHub2.Connection.InvokeAsync("SetVisibility", false);
            await adminHub.WaitForAsync((n, p) =>
                n == ChatHub.PresenceChanged
                && p.GetProperty("personId").GetGuid() == member
                && p.GetProperty("status").GetString() == PresenceStatus.Away);

            await memberHub2.Connection.InvokeAsync("SetVisibility", true);
            await adminHub.WaitForAsync((n, p) =>
                n == ChatHub.PresenceChanged
                && p.GetProperty("personId").GetGuid() == member
                && p.GetProperty("status").GetString() == PresenceStatus.Online);
        }

        // Still online via memberHub1; closing memberHub1 transitions to offline.
        await memberHub1.Connection.DisposeAsync();
        await adminHub.WaitForAsync((n, p) =>
            n == ChatHub.PresenceChanged
            && p.GetProperty("personId").GetGuid() == member
            && p.GetProperty("status").GetString() == PresenceStatus.Offline);

        await HubClient.SentinelAsync(f, outsiderHub);
        outsiderHub.Received.Any(e => e.Name == ChatHub.PresenceChanged && e.Payload.GetProperty("personId").GetGuid() == member).ShouldBeFalse();
    }

    private sealed class FakeHubContext(string connectionId) : HubCallerContext
    {
        public override string ConnectionId => connectionId;
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => null;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() { }
    }
}
