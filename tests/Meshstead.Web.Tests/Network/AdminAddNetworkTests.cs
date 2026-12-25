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

    [Fact]
    public async Task admin_can_opt_in_to_self_host_and_update_host_inventory_metadata()
    {
        var fam = await f.FamilyAsync();

        // 192.168.1.20 is MeshsteadFixture's HostAddresses: refused without allowSelfHost.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { endpoints = new[] { "192.168.1.20:22" } }).ToUrl("/api/admin/network");
            s.StatusCodeShouldBe(400);
        });

        // With allowSelfHost: true + alias/sshUser/notes -> 200.
        var added = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                endpoints = new[] { "192.168.1.20:22" },
                alias = "build-box",
                sshUser = "root",
                sshKey = "HOMELAB_SSH",
                notes = "Meshstead host",
                allowSelfHost = true,
            }).ToUrl("/api/admin/network");
            s.StatusCodeShouldBe(200);
        });
        var arr = JsonDocument.Parse(await added.ReadAsTextAsync()).RootElement;
        arr.GetArrayLength().ShouldBe(1);
        var id = arr[0].GetProperty("id").GetGuid();
        arr[0].GetProperty("alias").GetString().ShouldBe("build-box");
        arr[0].GetProperty("sshUser").GetString().ShouldBe("root");
        arr[0].GetProperty("sshKey").GetString().ShouldBe("HOMELAB_SSH");
        arr[0].GetProperty("notes").GetString().ShouldBe("Meshstead host");
        arr[0].GetProperty("allowSelfHost").GetBoolean().ShouldBeTrue();

        // PUT /api/admin/network/{id} updates alias/user/key/notes cleanly.
        var updated = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { alias = "build-box-main", sshUser = "ops", sshKey = "PROXMOX_SSH", notes = "Updated note" })
                .ToUrl($"/api/admin/network/{id}");
            s.StatusCodeShouldBe(200);
        });
        var doc = JsonDocument.Parse(await updated.ReadAsTextAsync()).RootElement;
        doc.GetProperty("alias").GetString().ShouldBe("build-box-main");
        doc.GetProperty("sshUser").GetString().ShouldBe("ops");
        doc.GetProperty("sshKey").GetString().ShouldBe("PROXMOX_SSH");
        doc.GetProperty("notes").GetString().ShouldBe("Updated note");
        doc.GetProperty("allowSelfHost").GetBoolean().ShouldBeTrue();
    }
}
