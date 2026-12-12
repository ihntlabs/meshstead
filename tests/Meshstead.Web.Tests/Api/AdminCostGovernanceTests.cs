using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Web.Admin;
using Shouldly;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class AdminCostGovernanceTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    [Fact]
    public async Task cost_summary_attributes_person_spend_applies_overrides_and_surfaces_cap_alerts()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        f.Model.Script(new FakeStep("answer", InputTokens: 1_000_000, OutputTokens: 100_000, CachedInputTokens: 0));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hello");

        // Projection should have resolved PersonId = fam.Jeff from TurnRecord
        await using (var q = f.Query())
        {
            var rec = (await q.Query<ProviderCallRecord>().ToListAsync()).ShouldHaveSingleItem();
            rec.PersonId.ShouldBe(fam.Jeff);
            rec.PersonResolved.ShouldBeTrue();
        }

        // Member is refused 403 on all cost-governance & audit-log routes
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url("/api/admin/cost-summary"); s.StatusCodeShouldBe(403); });
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url("/api/admin/cost-governance"); s.StatusCodeShouldBe(403); });
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Put.Json(new { alertThresholdPercent = 80 }).ToUrl("/api/admin/cost-governance"); s.StatusCodeShouldBe(403); });
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url("/api/admin/audit-log"); s.StatusCodeShouldBe(403); });

        // Configure custom pricing for fake/m ($2/1M in, $10/1M out -> $2 + $1 = $3.00) and daily cap of $2.50
        var putRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                dailyOrgCapUsd = 2.50m,
                monthlyOrgCapUsd = 50.00m,
                monthlyPerPersonCapUsd = 3.50m,
                alertThresholdPercent = 80,
                overrides = new[]
                {
                    new { provider = "fake", model = "m", inputPerMillionUsd = 2.0m, cachedInputPerMillionUsd = 0.5m, outputPerMillionUsd = 10.0m },
                },
            }).ToUrl("/api/admin/cost-governance");
            s.StatusCodeShouldBe(200);
        });
        var savedCfg = JsonSerializer.Deserialize<CostGovernanceView>(await putRes.ReadAsTextAsync(), WebJson)!;
        savedCfg.DailyOrgCapUsd.ShouldBe(2.50m);
        savedCfg.Overrides.ShouldHaveSingleItem().Model.ShouldBe("m");

        var summaryRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/admin/cost-summary?days=30");
            s.StatusCodeShouldBe(200);
        });
        var summary = JsonSerializer.Deserialize<AdminCostSummaryView>(await summaryRes.ReadAsTextAsync(), WebJson)!;
        summary.TodayUsd.ShouldBe(3.0m);
        summary.MonthToDateUsd.ShouldBe(3.0m);
        summary.WindowUsd.ShouldBe(3.0m);

        var modelRow = summary.ByModel.ShouldHaveSingleItem();
        modelRow.Provider.ShouldBe("fake");
        modelRow.Model.ShouldBe("m");
        modelRow.RateSource.ShouldBe("override");
        modelRow.EstimatedUsd.ShouldBe(3.0m);

        var personRow = summary.ByPerson.ShouldHaveSingleItem();
        personRow.PersonId.ShouldBe(fam.Jeff);
        personRow.OwnerName.ShouldBe("Jeff");
        personRow.EstimatedUsd.ShouldBe(3.0m);

        // Daily org cap ($2.50) exceeded, monthly per-person cap ($3.50) at 85.7% >= 80% threshold
        summary.ActiveAlerts.ShouldContain(a => a.Scope == "org_daily" && a.Tier == "exceeded");
        summary.ActiveAlerts.ShouldContain(a => a.Scope == "person_monthly" && a.Tier == "threshold" && a.PersonId == fam.Jeff);

        // Saving cost governance left an OrgAudit row visible on unified audit-log
        await using (var q = f.Query())
        {
            var audits = await q.Query<OrgAudit>().Where(a => a.OrgId == orgId && a.Kind == OrgAuditKind.CostGovernanceUpdated).ToListAsync();
            audits.ShouldHaveSingleItem().Actor.ShouldBe(fam.Jeff);
        }
    }

    [Fact]
    public async Task provider_call_record_initial_data_backfills_person_id_idempotently()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var turnId = Guid.NewGuid();
        var recordId = Guid.NewGuid();

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new TurnRecord { Id = turnId, ThreadId = fam.PJThread, Speaker = fam.Amanda, Agent = "jules" });
            s.Store(new ProviderCallRecord
            {
                Id = recordId,
                OrgId = orgId,
                ThreadId = fam.PJThread,
                TurnId = turnId,
                PersonId = null,
                PersonResolved = false,
                Agent = "jules",
                Purpose = "turn",
                Provider = "fake",
                Model = "m",
                InputTokens = 100,
                OutputTokens = 20,
                At = f.Clock.GetUtcNow(),
            });
            await s.SaveChangesAsync();
        }

        var backfill = new ProviderCallRecordInitialData();
        await backfill.Populate(f.Host.DocumentStore(), CancellationToken.None);

        await using (var q = f.Query())
        {
            var updated = (await q.LoadAsync<ProviderCallRecord>(recordId))!;
            updated.PersonId.ShouldBe(fam.Amanda);
            updated.PersonResolved.ShouldBeTrue();
        }

        // Running again is a fast idempotent no-op
        await backfill.Populate(f.Host.DocumentStore(), CancellationToken.None);
    }

    [Fact]
    public async Task unified_audit_log_merges_categories_filters_and_scopes_to_caller_org()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var otherOrgId = Guid.NewGuid();
        var baseTime = f.Clock.GetUtcNow().AddMinutes(10);

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(OrgAudit.Of(orgId, OrgAuditKind.CostGovernanceUpdated, fam.Jeff, baseTime.AddMinutes(4)));
            s.Insert(new RoomAudit { Id = Guid.NewGuid(), OrgId = orgId, RoomId = fam.G, Kind = RoomEventKind.OwnerChanged, Actor = fam.Jeff, Subject = fam.Amanda, At = baseTime.AddMinutes(3) });
            s.Insert(AgentAudit.Of(orgId, "jules", AgentAuditKind.ContainersOn, fam.Jeff, baseTime.AddMinutes(2)));
            s.Insert(DestinationAudit.Of(orgId, DestinationAuditKind.Allowed, fam.Jeff, "git.internal", 443, baseTime.AddMinutes(1)));
            // Different org must never leak
            s.Insert(OrgAudit.Of(otherOrgId, OrgAuditKind.OrgRenamed, Guid.NewGuid(), baseTime.AddMinutes(10)));
            await s.SaveChangesAsync();
        }

        var allRes = await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/audit-log"); s.StatusCodeShouldBe(200); });
        var all = JsonSerializer.Deserialize<List<AuditLogRow>>(await allRes.ReadAsTextAsync(), WebJson)!;
        all.Select(r => (r.Category, r.Kind)).Take(4).ShouldBe([
            ("org", "CostGovernanceUpdated"),
            ("room", "OwnerChanged"),
            ("agent", "ContainersOn"),
            ("network", "Allowed"),
        ]);
        all.ShouldNotContain(r => r.Kind == "OrgRenamed");

        var netRes = await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/audit-log?category=network"); s.StatusCodeShouldBe(200); });
        var net = JsonSerializer.Deserialize<List<AuditLogRow>>(await netRes.ReadAsTextAsync(), WebJson)!;
        var netRow = net.ShouldHaveSingleItem();
        netRow.Host.ShouldBe("git.internal");
        netRow.Port.ShouldBe(443);
    }
}
