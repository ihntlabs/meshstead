using System.Text.Json;
using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Admin;
using Meshstead.Web.Lifecycle;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class RollupProviderCallsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void rollup_key_separates_field_boundaries_deterministically()
    {
        var orgId = Guid.NewGuid();
        var day = new DateOnly(2025, 6, 15);
        var personId = Guid.NewGuid();

        var k1 = ProviderCallDailyRollup.KeyFor(orgId, day, personId, "a", "bc", "d");
        var k2 = ProviderCallDailyRollup.KeyFor(orgId, day, personId, "ab", "c", "d");
        var k3 = ProviderCallDailyRollup.KeyFor(orgId, day, personId, "a", "bc", "d");
        var kNone1 = ProviderCallDailyRollup.KeyFor(orgId, day, null, "a", "bc", "d");
        var kNone2 = ProviderCallDailyRollup.KeyFor(orgId, day, Guid.Empty, "a", "bc", "d");

        k1.ShouldNotBe(k2);
        k1.ShouldBe(k3);
        kNone1.ShouldBe(kNone2);
        kNone1.ShouldNotBe(k1);
    }

    [Fact]
    public async Task rollup_aggregates_old_turn_and_background_calls_and_leaves_recent_rows_raw()
    {
        var now = f.Clock.GetUtcNow();
        var cutoffDay = DateOnly.FromDateTime((now - RollupProviderCallsHandler.RawRetention).UtcDateTime);
        var oldDay = cutoffDay.AddDays(-5);
        var oldAt1 = new DateTimeOffset(oldDay.ToDateTime(new TimeOnly(8, 15)), TimeSpan.Zero);
        var oldAt2 = new DateTimeOffset(oldDay.ToDateTime(new TimeOnly(19, 45)), TimeSpan.Zero);
        var cutoffBoundaryAt = new DateTimeOffset(cutoffDay.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var recentAt = now - TimeSpan.FromDays(10);

        var orgId = Guid.NewGuid();
        var alice = Guid.NewGuid();
        var threadId = Guid.NewGuid();

        var oldTurn1 = Guid.NewGuid();
        var oldTurn2 = Guid.NewGuid();
        var oldBg1 = Guid.NewGuid();
        var oldBg2 = Guid.NewGuid();
        var boundaryTurn = Guid.NewGuid();
        var recentTurn = Guid.NewGuid();
        var recentBg = Guid.NewGuid();

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Store(
                new ProviderCallRecord
                {
                    Id = oldTurn1, OrgId = orgId, ThreadId = threadId, TurnId = Guid.NewGuid(),
                    PersonId = alice, PersonResolved = true, Agent = "jules", Purpose = "turn",
                    Provider = "openai", Model = "gpt-5", InputTokens = 1000, OutputTokens = 200, CachedInputTokens = 300, At = oldAt1,
                },
                new ProviderCallRecord
                {
                    Id = oldTurn2, OrgId = orgId, ThreadId = threadId, TurnId = Guid.NewGuid(),
                    PersonId = alice, PersonResolved = true, Agent = "jules", Purpose = "compaction",
                    Provider = "openai", Model = "gpt-5", InputTokens = 500, OutputTokens = 100, CachedInputTokens = 50, At = oldAt2,
                },
                new ProviderCallRecord
                {
                    Id = boundaryTurn, OrgId = orgId, ThreadId = threadId, TurnId = Guid.NewGuid(),
                    PersonId = alice, PersonResolved = true, Agent = "jules", Purpose = "turn",
                    Provider = "openai", Model = "gpt-5", InputTokens = 400, OutputTokens = 40, CachedInputTokens = 0, At = cutoffBoundaryAt,
                },
                new ProviderCallRecord
                {
                    Id = recentTurn, OrgId = orgId, ThreadId = threadId, TurnId = Guid.NewGuid(),
                    PersonId = alice, PersonResolved = true, Agent = "jules", Purpose = "turn",
                    Provider = "openai", Model = "gpt-5", InputTokens = 700, OutputTokens = 70, CachedInputTokens = 100, At = recentAt,
                });

            session.Store(
                new BackgroundProviderCallRecord
                {
                    Id = oldBg1, OrgId = orgId, ThreadId = threadId, Agent = "jules", Purpose = "memory learning",
                    Provider = "openai", Model = "gpt-5", InputTokens = 250, OutputTokens = 25, CachedInputTokens = 10, At = oldAt1,
                },
                new BackgroundProviderCallRecord
                {
                    Id = oldBg2, OrgId = orgId, ThreadId = threadId, Agent = "jules", Purpose = "skill review",
                    Provider = "openai", Model = "gpt-5", InputTokens = 350, OutputTokens = 35, CachedInputTokens = 20, At = oldAt2,
                },
                new BackgroundProviderCallRecord
                {
                    Id = recentBg, OrgId = orgId, ThreadId = threadId, Agent = "jules", Purpose = "memory learning",
                    Provider = "openai", Model = "gpt-5", InputTokens = 120, OutputTokens = 12, CachedInputTokens = 0, At = recentAt,
                });
            await session.SaveChangesAsync();
        }

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .SendMessageAndWaitAsync(new RollupProviderCalls(now));

        await using var q = store.QuerySession();
        // Old rows deleted atomically; cutoff-day boundary and recent rows remain raw.
        (await q.LoadAsync<ProviderCallRecord>(oldTurn1)).ShouldBeNull();
        (await q.LoadAsync<ProviderCallRecord>(oldTurn2)).ShouldBeNull();
        (await q.LoadAsync<BackgroundProviderCallRecord>(oldBg1)).ShouldBeNull();
        (await q.LoadAsync<BackgroundProviderCallRecord>(oldBg2)).ShouldBeNull();

        (await q.LoadAsync<ProviderCallRecord>(boundaryTurn)).ShouldNotBeNull();
        (await q.LoadAsync<ProviderCallRecord>(recentTurn)).ShouldNotBeNull();
        (await q.LoadAsync<BackgroundProviderCallRecord>(recentBg)).ShouldNotBeNull();

        var rollups = await q.Query<ProviderCallDailyRollup>().Where(r => r.OrgId == orgId).ToListAsync();
        rollups.Count.ShouldBe(2);

        var aliceRollup = rollups.Single(r => r.PersonId == alice);
        aliceRollup.Day.ShouldBe(oldDay);
        aliceRollup.DayStartUtc.ShouldBe(new DateTimeOffset(oldDay.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
        aliceRollup.Calls.ShouldBe(2);
        aliceRollup.InputTokens.ShouldBe(1500);
        aliceRollup.OutputTokens.ShouldBe(300);
        aliceRollup.CachedInputTokens.ShouldBe(350);

        var bgRollup = rollups.Single(r => r.PersonId is null);
        bgRollup.Day.ShouldBe(oldDay);
        bgRollup.Calls.ShouldBe(2);
        bgRollup.InputTokens.ShouldBe(600);
        bgRollup.OutputTokens.ShouldBe(60);
        bgRollup.CachedInputTokens.ShouldBe(30);
    }

    [Fact]
    public async Task rollup_is_idempotent_and_accumulates_late_rows_onto_existing_day_rollup()
    {
        var now = f.Clock.GetUtcNow();
        var oldDay = DateOnly.FromDateTime((now - TimeSpan.FromDays(110)).UtcDateTime);
        var oldAt1 = new DateTimeOffset(oldDay.ToDateTime(new TimeOnly(10, 0)), TimeSpan.Zero);
        var oldAt2 = new DateTimeOffset(oldDay.ToDateTime(new TimeOnly(14, 0)), TimeSpan.Zero);

        var orgId = Guid.NewGuid();
        var personId = Guid.NewGuid();
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();

        await using (var session = store.LightweightSession())
        {
            session.Store(new ProviderCallRecord
            {
                Id = Guid.NewGuid(), OrgId = orgId, ThreadId = Guid.NewGuid(), TurnId = Guid.NewGuid(),
                PersonId = personId, PersonResolved = true, Agent = "jules", Purpose = "turn",
                Provider = "anthropic", Model = "claude-sonnet-4-5", InputTokens = 1000, OutputTokens = 200, CachedInputTokens = 400, At = oldAt1,
            });
            await session.SaveChangesAsync();
        }

        // First rollup
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .SendMessageAndWaitAsync(new RollupProviderCalls(now));

        // Second rollup with no new raw rows -> zero double-counting
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .SendMessageAndWaitAsync(new RollupProviderCalls(now));

        var expectedKey = ProviderCallDailyRollup.KeyFor(orgId, oldDay, personId, "jules", "anthropic", "claude-sonnet-4-5");
        await using (var q1 = store.QuerySession())
        {
            var r = (await q1.LoadAsync<ProviderCallDailyRollup>(expectedKey)).ShouldNotBeNull();
            r.Calls.ShouldBe(1);
            r.InputTokens.ShouldBe(1000);
            r.OutputTokens.ShouldBe(200);
            r.CachedInputTokens.ShouldBe(400);
        }

        // Late / next-batch raw row for the exact same bucket arrives -> accumulates without overwriting
        await using (var session = store.LightweightSession())
        {
            session.Store(new ProviderCallRecord
            {
                Id = Guid.NewGuid(), OrgId = orgId, ThreadId = Guid.NewGuid(), TurnId = Guid.NewGuid(),
                PersonId = personId, PersonResolved = true, Agent = "jules", Purpose = "turn",
                Provider = "anthropic", Model = "claude-sonnet-4-5", InputTokens = 500, OutputTokens = 150, CachedInputTokens = 100, At = oldAt2,
            });
            await session.SaveChangesAsync();
        }

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .SendMessageAndWaitAsync(new RollupProviderCalls(now));

        await using var q2 = store.QuerySession();
        (await q2.Query<ProviderCallRecord>().Where(c => c.OrgId == orgId).CountAsync()).ShouldBe(0);
        var accumulated = (await q2.LoadAsync<ProviderCallDailyRollup>(expectedKey)).ShouldNotBeNull();
        accumulated.Calls.ShouldBe(2);
        accumulated.InputTokens.ShouldBe(1500);
        accumulated.OutputTokens.ShouldBe(350);
        accumulated.CachedInputTokens.ShouldBe(500);
    }

    [Fact]
    public async Task admin_usage_and_cost_summary_return_identical_totals_before_and_after_rollup()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        var now = f.Clock.GetUtcNow();
        var oldDay1 = DateOnly.FromDateTime((now - TimeSpan.FromDays(120)).UtcDateTime);
        var oldDay2 = DateOnly.FromDateTime((now - TimeSpan.FromDays(105)).UtcDateTime);
        var recentAt = now - TimeSpan.FromDays(5);

        Guid orgId;
        await using (var session = store.LightweightSession())
        {
            orgId = (await session.LoadAsync<Person>(fam.Jeff))!.OrgId;
            session.Store(new CostGovernanceConfig
            {
                OrgId = orgId,
                Overrides =
                [
                    new ModelPriceOverride("openai", "gpt-5", InputPerMillionUsd: 10m, CachedInputPerMillionUsd: 2m, OutputPerMillionUsd: 30m),
                    new ModelPriceOverride("anthropic", "claude-sonnet-4-5", InputPerMillionUsd: 3m, CachedInputPerMillionUsd: 0.3m, OutputPerMillionUsd: 15m),
                ],
            });
            session.Store(
                new ProviderCallRecord
                {
                    Id = Guid.NewGuid(), OrgId = orgId, ThreadId = fam.PJThread, TurnId = Guid.NewGuid(),
                    PersonId = fam.Jeff, PersonResolved = true, Agent = "jules", Purpose = "turn",
                    Provider = "openai", Model = "gpt-5", InputTokens = 100_000, OutputTokens = 20_000, CachedInputTokens = 40_000,
                    At = new DateTimeOffset(oldDay1.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero),
                },
                new ProviderCallRecord
                {
                    Id = Guid.NewGuid(), OrgId = orgId, ThreadId = fam.PJThread, TurnId = Guid.NewGuid(),
                    PersonId = fam.Jeff, PersonResolved = true, Agent = "jules", Purpose = "turn",
                    Provider = "openai", Model = "gpt-5", InputTokens = 50_000, OutputTokens = 10_000, CachedInputTokens = 10_000,
                    At = new DateTimeOffset(oldDay1.ToDateTime(new TimeOnly(15, 0)), TimeSpan.Zero),
                },
                new ProviderCallRecord
                {
                    Id = Guid.NewGuid(), OrgId = orgId, ThreadId = fam.PJThread, TurnId = Guid.NewGuid(),
                    PersonId = fam.Amanda, PersonResolved = true, Agent = "jules", Purpose = "turn",
                    Provider = "anthropic", Model = "claude-sonnet-4-5", InputTokens = 200_000, OutputTokens = 50_000, CachedInputTokens = 100_000,
                    At = new DateTimeOffset(oldDay2.ToDateTime(new TimeOnly(11, 30)), TimeSpan.Zero),
                },
                new ProviderCallRecord
                {
                    Id = Guid.NewGuid(), OrgId = orgId, ThreadId = fam.PJThread, TurnId = Guid.NewGuid(),
                    PersonId = fam.Jeff, PersonResolved = true, Agent = "jules", Purpose = "turn",
                    Provider = "openai", Model = "gpt-5", InputTokens = 30_000, OutputTokens = 5_000, CachedInputTokens = 0,
                    At = recentAt,
                });
            session.Store(new BackgroundProviderCallRecord
            {
                Id = Guid.NewGuid(), OrgId = orgId, ThreadId = fam.PJThread, Agent = "jules", Purpose = "memory learning",
                Provider = "openai", Model = "gpt-5", InputTokens = 25_000, OutputTokens = 5_000, CachedInputTokens = 5_000,
                At = new DateTimeOffset(oldDay1.ToDateTime(new TimeOnly(18, 0)), TimeSpan.Zero),
            });
            await session.SaveChangesAsync();
        }

        async Task<List<UsageRow>> GetUsageAsync()
        {
            var r = await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/usage?days=365"); s.StatusCodeShouldBe(200); });
            return JsonSerializer.Deserialize<List<UsageRow>>(await r.ReadAsTextAsync(), Web)!;
        }

        async Task<AdminCostSummaryView> GetCostAsync()
        {
            var r = await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/cost-summary?days=365"); s.StatusCodeShouldBe(200); });
            return JsonSerializer.Deserialize<AdminCostSummaryView>(await r.ReadAsTextAsync(), Web)!;
        }

        var usageBefore = await GetUsageAsync();
        var costBefore = await GetCostAsync();
        usageBefore.ShouldNotBeEmpty();
        costBefore.WindowUsd.ShouldBeGreaterThan(0m);

        // Run rollup
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .SendMessageAndWaitAsync(new RollupProviderCalls(now));

        // Verify old rows actually moved to rollups
        await using (var q = store.QuerySession())
        {
            (await q.Query<ProviderCallRecord>().Where(c => c.OrgId == orgId).CountAsync()).ShouldBe(1);
            (await q.Query<BackgroundProviderCallRecord>().Where(c => c.OrgId == orgId).CountAsync()).ShouldBe(0);
            (await q.Query<ProviderCallDailyRollup>().Where(r => r.OrgId == orgId).CountAsync()).ShouldBe(3);
        }

        var usageAfter = await GetUsageAsync();
        var costAfter = await GetCostAsync();

        usageAfter.ShouldBe(usageBefore);
        costAfter.TodayUsd.ShouldBe(costBefore.TodayUsd);
        costAfter.MonthToDateUsd.ShouldBe(costBefore.MonthToDateUsd);
        costAfter.WindowUsd.ShouldBe(costBefore.WindowUsd);
        costAfter.ByModel.ShouldBe(costBefore.ByModel);
        costAfter.ByPerson.ShouldBe(costBefore.ByPerson);
        costAfter.ByDay.ShouldBe(costBefore.ByDay);
    }

    [Fact]
    public async Task m_s9_projection_reads_event_org_and_person_directly_and_falls_back_for_legacy_events()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        var now = f.Clock.GetUtcNow();

        Guid famOrgId;
        await using (var q = store.QuerySession())
            famOrgId = (await q.LoadAsync<Person>(fam.Jeff))!.OrgId;

        // 1. Modern M-S9 events appended to a synthetic stream with NO ConversationThread and NO TurnRecord.
        var orphanStreamId = Guid.NewGuid();
        var modernOrgId = Guid.NewGuid();
        var modernPersonId = Guid.NewGuid();
        var missingTurnId1 = Guid.NewGuid();
        var missingTurnId2 = Guid.NewGuid();
        var missingTurnId3 = Guid.NewGuid();

        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream<ConversationThread>(
                orphanStreamId,
                new TurnStepDecided(
                    missingTurnId1, 1, Guid.NewGuid(), "jules", "hi", [],
                    new TokenUsage("openai", "gpt-5", 100, 20, 10), now,
                    OrgId: modernOrgId, PersonId: modernPersonId),
                new TurnStepDecided(
                    missingTurnId2, 1, Guid.NewGuid(), "jules", "sys", [],
                    new TokenUsage("openai", "gpt-5", 50, 10, 0), now,
                    OrgId: modernOrgId, PersonId: null),
                new ThreadCompacted(
                    Guid.NewGuid(), orphanStreamId, Guid.NewGuid(), modernOrgId, missingTurnId3, "jules", [], 1,
                    "summary", new TokenUsage("openai", "gpt-5", 200, 30, 0), now,
                    PersonId: modernPersonId));
            await session.SaveChangesAsync();
        }

        // 2. Legacy pre-M-S9 events (OrgId = null on TurnStepDecided, PersonId = null on ThreadCompacted)
        // appended to a real thread with an already-committed TurnRecord -> falls back cleanly to ConversationThread / TurnRecord.
        var legacyTurnId = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Store(new TurnRecord
            {
                Id = legacyTurnId,
                ThreadId = fam.PJThread,
                Agent = "jules",
                Speaker = fam.Jeff,
                Status = TurnStatus.Completed,
                StartedAt = now,
            });
            await session.SaveChangesAsync();
        }

        await using (var session = store.LightweightSession())
        {
            session.Events.Append(
                fam.PJThread,
                new TurnStepDecided(
                    legacyTurnId, 1, Guid.NewGuid(), "jules", "legacy", [],
                    new TokenUsage("fake", "legacy-m", 77, 7, 0), now),
                new ThreadCompacted(
                    Guid.NewGuid(), fam.PJThread, Guid.Empty, Guid.Empty, legacyTurnId, "jules", [], 1,
                    "legacy summary", new TokenUsage("fake", "legacy-m", 88, 8, 0), now));
            await session.SaveChangesAsync();
        }

        await using var verify = store.QuerySession();
        var modernRecords = await verify.Query<ProviderCallRecord>().Where(r => r.ThreadId == orphanStreamId).ToListAsync();
        modernRecords.Count.ShouldBe(3);

        var modernTurn = modernRecords.Single(r => r.TurnId == missingTurnId1);
        modernTurn.OrgId.ShouldBe(modernOrgId);
        modernTurn.PersonId.ShouldBe(modernPersonId);
        modernTurn.Purpose.ShouldBe("turn");

        var modernSystemTurn = modernRecords.Single(r => r.TurnId == missingTurnId2);
        modernSystemTurn.OrgId.ShouldBe(modernOrgId);
        modernSystemTurn.PersonId.ShouldBeNull();

        var modernCompact = modernRecords.Single(r => r.TurnId == missingTurnId3);
        modernCompact.OrgId.ShouldBe(modernOrgId);
        modernCompact.PersonId.ShouldBe(modernPersonId);
        modernCompact.Purpose.ShouldBe("compaction");

        var legacyRecords = await verify.Query<ProviderCallRecord>().Where(r => r.TurnId == legacyTurnId).ToListAsync();
        legacyRecords.Count.ShouldBe(2);
        legacyRecords.ShouldAllBe(r => r.OrgId == famOrgId && r.PersonId == fam.Jeff);
    }
}
