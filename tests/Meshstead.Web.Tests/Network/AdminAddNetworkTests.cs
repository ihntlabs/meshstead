using System.Text.Json;
using Alba;
using Marten;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Network;

[Collection("meshstead")]
public class AdminAddNetworkTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task admin_can_add_lan_and_public_endpoints_idempotently_and_delete_cuts_open_tunnels()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);

        // Non-admin member cannot add addresses.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { endpoints = new[] { "10.0.0.12:22" } }).ToUrl("/api/admin/network");
            s.StatusCodeShouldBe(403);
        });

        // Loopback (GuardFloor) is refused with 400.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { endpoints = new[] { "127.0.0.1:22" } }).ToUrl("/api/admin/network");
            s.StatusCodeShouldBe(400);
        });

        // Admin adds LAN host (with defaultPort=22) + external public endpoint -> 200 with updated list.
        var addRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { endpoints = new[] { "10.0.0.12", "93.184.216.34:5432" }, defaultPort = 22 })
                .ToUrl("/api/admin/network");
            s.StatusCodeShouldBe(200);
        });

        var list = JsonDocument.Parse(await addRes.ReadAsTextAsync()).RootElement;
        list.GetArrayLength().ShouldBe(2);
        list[0].GetProperty("host").GetString().ShouldBe("10.0.0.12");
        list[0].GetProperty("port").GetInt32().ShouldBe(22);
        list[0].GetProperty("addresses").EnumerateArray().Select(x => x.GetString()).ShouldBe(["10.0.0.12"]);
        list[1].GetProperty("host").GetString().ShouldBe("93.184.216.34");
        list[1].GetProperty("port").GetInt32().ShouldBe(5432);
        list[1].GetProperty("addresses").GetArrayLength().ShouldBe(0);

        var lanEntryId = list[0].GetProperty("id").GetGuid();

        // Re-adding one existing + one new skips the duplicate cleanly without error.
        var addAgainRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { endpoints = new[] { "10.0.0.12:22", "10.0.0.13:22" } }).ToUrl("/api/admin/network");
            s.StatusCodeShouldBe(200);
        });
        JsonDocument.Parse(await addAgainRes.ReadAsTextAsync()).RootElement.GetArrayLength().ShouldBe(3);

        // Open an egress window + connection for 10.0.0.12:22, then remove via DELETE -> cuts live connection immediately.
        await using var scope = f.Host.Services.CreateAsyncScope();
        var windows = scope.ServiceProvider.GetRequiredService<EgressWindows>();
        var key = WorkspaceKey.ForPerson(fam.Jeff, "jules");
        using var window = await windows.OpenAsync(key, new OrgId(orgId), new RoomId(fam.PJ), default);
        using var conn = windows.Register(key);
        conn.Admit(EgressKind.Connect, "10.0.0.12", 22, overRate: false, maxOpen: 64).ShouldBeNull();
        conn.Open().ShouldBe(EgressAnswer.Ok);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Delete.Url($"/api/admin/network/{lanEntryId}");
            s.StatusCodeShouldBe(204);
        });

        conn.Cut.IsCancellationRequested.ShouldBeTrue();
        conn.End.ShouldBe(EgressEnd.SwitchedOff);

        await using var q = f.Query();
        var allowedAudits = await q.Query<DestinationAudit>()
            .Where(a => a.OrgId == orgId && a.Kind == DestinationAuditKind.Allowed)
            .ToListAsync();
        allowedAudits.Count.ShouldBe(3);
    }
}
