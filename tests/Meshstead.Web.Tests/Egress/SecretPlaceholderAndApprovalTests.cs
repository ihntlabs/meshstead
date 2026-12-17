using System.Text.Json;
using Alba;
using Marten;
using Meshstead.Connections;
using Meshstead.Egress;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Web.Egress;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Egress;

[Collection("meshstead")]
public class SecretPlaceholderAndApprovalTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task host_bound_secret_crud_and_placeholder_resolution_never_expose_real_value()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);

        // Save host-bound token
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                kind = "token",
                description = "Stripe API",
                value = "sk_live_secret_xyz",
                allowedHosts = new[] { "API.Stripe.COM", "*.stripe.com" },
            }).ToUrl("/api/me/secrets/stripe_key");
            s.StatusCodeShouldBe(200);
        });
        var json = JsonDocument.Parse(await res.ReadAsTextAsync()).RootElement;
        json.GetProperty("allowedHosts").EnumerateArray().Select(x => x.GetString()).ToArray()
            .ShouldBe(["*.stripe.com", "api.stripe.com"]);
        (await res.ReadAsTextAsync()).ShouldNotContain("sk_live_secret_xyz");

        // Reject invalid host pattern or ssh_key host pinning
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                kind = "token",
                description = "Bad",
                value = "abc",
                allowedHosts = new[] { "*.com" },
            }).ToUrl("/api/me/secrets/bad_host");
            s.StatusCodeShouldBe(400);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                kind = "ssh_key",
                description = "SSH",
                allowedHosts = new[] { "github.com" },
            }).ToUrl("/api/me/secrets/ssh_pinned");
            s.StatusCodeShouldBe(400);
        });

        // Update allowedHosts without re-entering value -> secret still unseals and uses placeholder
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                kind = "token",
                description = "Stripe API v2",
                allowedHosts = new[] { "api.stripe.com" },
            }).ToUrl("/api/me/secrets/STRIPE_KEY");
            s.StatusCodeShouldBe(200);
        });

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<UserSecretStore>();
            using var resolved = await store.ResolveCommandSecretsAsync(
                new OrgId(orgId), new PersonId(fam.Jeff), ["STRIPE_KEY"], CancellationToken.None);
            resolved.MissingName.ShouldBeNull();
            resolved.Env["STRIPE_KEY"].ShouldStartWith(UserSecretRules.PlaceholderPrefix);
            resolved.Env["STRIPE_KEY"].ShouldNotBe("sk_live_secret_xyz");
            resolved.RawSecrets.ShouldBe(["sk_live_secret_xyz"]);
            resolved.SecretInjectionLease.ShouldNotBeNull();
            resolved.SecretInjectionLease!.Live.ShouldBeTrue();
            resolved.SecretInjectionLease.AllowsAnyHost("api.stripe.com").ShouldBeTrue();
            resolved.SecretInjectionLease.AllowsAnyHost("evil.com").ShouldBeFalse();
        }

        // Omitting allowedHosts preserves existing host pinning; explicit empty array clears it
        var keepRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "token", description = "Stripe API v3" }).ToUrl("/api/me/secrets/STRIPE_KEY");
            s.StatusCodeShouldBe(200);
        });
        JsonDocument.Parse(await keepRes.ReadAsTextAsync()).RootElement
            .GetProperty("allowedHosts").EnumerateArray().Select(x => x.GetString()).ToArray()
            .ShouldBe(["api.stripe.com"]);

        var clearRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "token", description = "Stripe API v4", allowedHosts = Array.Empty<string>() })
                .ToUrl("/api/me/secrets/STRIPE_KEY");
            s.StatusCodeShouldBe(200);
        });
        var clearJson = JsonDocument.Parse(await clearRes.ReadAsTextAsync()).RootElement;
        (clearJson.TryGetProperty("allowedHosts", out var ah) && ah.ValueKind != JsonValueKind.Null).ShouldBeFalse();
    }

    [Fact]
    public async Task interactive_egress_approval_lifecycle_enforces_admin_only_and_updates_policy_and_audit()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;
        await f.CreateAgentAsync(admin);
        var orgId = await f.OrgOfAsync(admin);
        var roomId = await f.CreateSharedRoomAsync(admin, "Lab", [member], ["jules"]);
        var threadId = await f.StartThreadAsync(admin, roomId);
        var workspaceKey = $"r-{roomId:N}-jules";

        // Put org in allowlist mode
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { mode = "allowlist", presets = Array.Empty<string>(), allowedHosts = new[] { "api.github.com" } })
                .ToUrl("/api/admin/workspace-network");
            s.StatusCodeShouldBe(204);
        });

        var reqId = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new EgressApprovalRequest
            {
                Id = reqId,
                OrgId = orgId,
                RoomId = roomId,
                ThreadId = threadId,
                WorkspaceKey = workspaceKey,
                Agent = "jules",
                RequestedBy = member,
                Hosts = ["registry.npmjs.org"],
                Status = EgressApprovalStatus.Pending,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await s.SaveChangesAsync();
        }

        // Outsider gets 404
        await f.Host.Scenario(s =>
        {
            s.AsPerson(outsider);
            s.Get.Url($"/api/threads/{threadId}/egress-approvals");
            s.StatusCodeShouldBe(404);
        });

        // Room member sees card with canDecide: false, and gets 403 on decide
        var memberList = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Get.Url($"/api/threads/{threadId}/egress-approvals");
            s.StatusCodeShouldBe(200);
        });
        var memberJson = JsonDocument.Parse(await memberList.ReadAsTextAsync()).RootElement;
        memberJson.GetArrayLength().ShouldBe(1);
        memberJson[0].GetProperty("canDecide").GetBoolean().ShouldBeFalse();

        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Post.Json(new { decision = "once" }).ToUrl($"/api/egress-approvals/{reqId}/decide");
            s.StatusCodeShouldBe(403);
        });

        // Admin approves once (15m)
        var decideOnce = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { decision = "once" }).ToUrl($"/api/egress-approvals/{reqId}/decide");
            s.StatusCodeShouldBe(200);
        });
        var onceJson = JsonDocument.Parse(await decideOnce.ReadAsTextAsync()).RootElement;
        onceJson.GetProperty("status").GetString().ShouldBe("approved_once");

        // Policy allows registry.npmjs.org now, but expires after 16m
        var policySource = new MartenEgressPolicySource(f.Host.DocumentStore());
        var activePolicy = await policySource.ReadAsync(new OrgId(orgId), new RoomId(roomId), workspaceKey, CancellationToken.None);
        activePolicy.AllowsHost("registry.npmjs.org").ShouldBeTrue();
        activePolicy.AllowsHost("evil.com").ShouldBeFalse();

        var futureClock = new FixedTimeProvider(DateTimeOffset.UtcNow.AddMinutes(16));
        var expiredPolicySource = new MartenEgressPolicySource(f.Host.DocumentStore(), futureClock);
        var expiredPolicy = await expiredPolicySource.ReadAsync(new OrgId(orgId), new RoomId(roomId), workspaceKey, CancellationToken.None);
        expiredPolicy.AllowsHost("registry.npmjs.org").ShouldBeFalse();

        // Admin approves a second request for workspace, lists & revokes via admin API
        var req2Id = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new EgressApprovalRequest
            {
                Id = req2Id,
                OrgId = orgId,
                RoomId = roomId,
                ThreadId = threadId,
                WorkspaceKey = workspaceKey,
                Agent = "jules",
                RequestedBy = admin,
                Hosts = ["pypi.org"],
                Status = EgressApprovalStatus.Pending,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await s.SaveChangesAsync();
        }

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { decision = "workspace" }).ToUrl($"/api/egress-approvals/{req2Id}/decide");
            s.StatusCodeShouldBe(200);
        });

        var grantsRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/workspace-network/grants");
            s.StatusCodeShouldBe(200);
        });
        var grantsJson = JsonDocument.Parse(await grantsRes.ReadAsTextAsync()).RootElement;
        var pypiGrant = grantsJson.EnumerateArray().First(g => g.GetProperty("hostPattern").GetString() == "pypi.org");
        var pypiGrantId = pypiGrant.GetProperty("id").GetGuid();

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Delete.Url($"/api/admin/workspace-network/grants/{pypiGrantId}");
            s.StatusCodeShouldBe(204);
        });

        var afterRevoke = await policySource.ReadAsync(new OrgId(orgId), new RoomId(roomId), workspaceKey, CancellationToken.None);
        afterRevoke.AllowsHost("pypi.org").ShouldBeFalse();

        // Turning workspace network Off overrides any active workspace grant
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { mode = "off" }).ToUrl("/api/admin/workspace-network");
            s.StatusCodeShouldBe(204);
        });
        var offPolicy = await policySource.ReadAsync(new OrgId(orgId), new RoomId(roomId), workspaceKey, CancellationToken.None);
        offPolicy.OrgOn.ShouldBeFalse();

        await using var q = f.Query();
        var audits = await q.Query<OrgAudit>().Where(a => a.OrgId == orgId).ToListAsync();
        audits.ShouldContain(a => a.Kind == OrgAuditKind.WorkspaceEgressGranted);
        audits.ShouldContain(a => a.Kind == OrgAuditKind.WorkspaceEgressGrantRevoked);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
