using System.Text.Json;
using System.Text.Json.Serialization;
using Meshstead.Rooms;
using Meshstead.Web.Usage;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class MyUsageTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private async Task<(Guid RoomId, Guid ThreadId)> AmandaPrivateAsync(Family fam)
    {
        var roomId = await f.PrivateRoomAsync(fam.Amanda);
        var threadId = await f.StartThreadAsync(fam.Amanda, roomId);
        return (roomId, threadId);
    }

    [Fact]
    public async Task me_usage_strictly_isolates_member_spend_and_never_leaks_org_caps_rates_or_other_usage()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var (_, paThread) = await AmandaPrivateAsync(fam);
        var now = f.Clock.GetUtcNow();

        // Admin configures dailyOrgCap=100, monthlyOrgCap=500, monthlyPerPersonCap=10,
        // override rate $7.77/1M input on fake/secret-model, EnforceHardCaps = true.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                dailyOrgCapUsd = 100m,
                monthlyOrgCapUsd = 500m,
                monthlyPerPersonCapUsd = 10m,
                alertThresholdPercent = 80,
                enforceHardCaps = true,
                overrides = new[]
                {
                    new { provider = "fake", model = "secret-model", inputPerMillionUsd = 7.77m, cachedInputPerMillionUsd = 0m, outputPerMillionUsd = 0m },
                },
            }).ToUrl("/api/admin/cost-governance");
            s.StatusCodeShouldBe(200);
        });

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            // Member A (Amanda) direct turn: 234,567 in = $1.822586
            s.Store(new ProviderCallRecord
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                ThreadId = paThread,
                TurnId = Guid.NewGuid(),
                PersonId = fam.Amanda,
                PersonResolved = true,
                Agent = "jules",
                Purpose = "turn",
                Provider = "fake",
                Model = "secret-model",
                InputTokens = 234_567,
                OutputTokens = 0,
                CachedInputTokens = 0,
                At = now,
            });
            // Member A subagent/advisor background call: 123,456 in = $0.959253
            s.Store(new BackgroundProviderCallRecord
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                ThreadId = paThread,
                PersonId = fam.Amanda,
                Agent = "jules",
                Purpose = "subagent",
                Provider = "fake",
                Model = "secret-model",
                InputTokens = 123_456,
                OutputTokens = 0,
                CachedInputTokens = 0,
                At = now,
            });
            // Member B (Jeff) call on a different model — MUST NOT appear for Amanda
            s.Store(new ProviderCallRecord
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                ThreadId = fam.PJThread,
                TurnId = Guid.NewGuid(),
                PersonId = fam.Jeff,
                PersonResolved = true,
                Agent = "jules",
                Purpose = "turn",
                Provider = "anthropic",
                Model = "claude-opus-4-other-member",
                InputTokens = 444_444,
                OutputTokens = 0,
                CachedInputTokens = 0,
                At = now,
            });
            // Unattributed background learner (PersonId == null) — MUST NOT appear for Amanda
            s.Store(new BackgroundProviderCallRecord
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                ThreadId = fam.PJThread,
                PersonId = null,
                Agent = "jules",
                Purpose = "memory learning",
                Provider = "openai",
                Model = "gpt-4o-background-learner",
                InputTokens = 888_888,
                OutputTokens = 0,
                CachedInputTokens = 0,
                At = now,
            });
            await s.SaveChangesAsync();
        }

        // Act as Member A (Amanda)
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/me/usage?days=30");
            s.StatusCodeShouldBe(200);
        });
        var rawJson = await res.ReadAsTextAsync();

        // Strict Wall-1 JSON property-key allowlist assertions (prevents org cap / override rate leakage)
        using (var doc = JsonDocument.Parse(rawJson))
        {
            var root = doc.RootElement;
            root.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ShouldBe(
                new[]
                {
                    "byDay", "byModel", "cachedInputTokens", "days", "inputTokens", "monthToDateUsd",
                    "orgCapBlocked", "orgCapMessage", "outputTokens", "personalCap", "todayUsd",
                    "totalCalls", "windowUsd",
                }.OrderBy(n => n, StringComparer.Ordinal));

            root.GetProperty("personalCap").EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ShouldBe(
                new[]
                {
                    "alertThresholdPercent", "capUsd", "currentUsd", "enforced",
                    "percentUsed", "remainingUsd", "resetsAtUtc", "tier",
                }.OrderBy(n => n, StringComparer.Ordinal));

            foreach (var row in root.GetProperty("byModel").EnumerateArray())
            {
                row.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ShouldBe(
                    new[] { "calls", "cachedInputTokens", "estimatedUsd", "inputTokens", "model", "outputTokens", "provider" }
                        .OrderBy(n => n, StringComparer.Ordinal));
            }

            foreach (var row in root.GetProperty("byDay").EnumerateArray())
            {
                row.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ShouldBe(
                    new[] { "calls", "cachedInputTokens", "day", "estimatedUsd", "inputTokens", "outputTokens" }
                        .OrderBy(n => n, StringComparer.Ordinal));
            }
        }

        // Member B and unattributed background usage must never appear
        rawJson.ShouldNotContain("rateSource");
        rawJson.ShouldNotContain("inputPerMillionUsd");
        rawJson.ShouldNotContain("cachedInputPerMillionUsd");
        rawJson.ShouldNotContain("outputPerMillionUsd");
        rawJson.ShouldNotContain("claude-opus-4-other-member");
        rawJson.ShouldNotContain("444444");
        rawJson.ShouldNotContain("gpt-4o-background-learner");
        rawJson.ShouldNotContain("888888");

        var view = JsonSerializer.Deserialize<MyUsageSummaryView>(rawJson, WebJson)!;
        view.Days.ShouldBe(30);
        view.TotalCalls.ShouldBe(2);
        view.InputTokens.ShouldBe(358_023);
        view.TodayUsd.ShouldBe(2.7818m);
        view.MonthToDateUsd.ShouldBe(2.7818m);
        view.WindowUsd.ShouldBe(2.7818m);
        view.PersonalCap.CapUsd.ShouldBe(10m);
        view.PersonalCap.CurrentUsd.ShouldBe(2.7818m);
        view.PersonalCap.RemainingUsd.ShouldBe(7.2182m);
        view.PersonalCap.PercentUsed.ShouldBe(27.8m);
        view.PersonalCap.Tier.ShouldBe("ok");
        view.PersonalCap.Enforced.ShouldBeTrue();
        view.OrgCapBlocked.ShouldBeFalse();
        view.OrgCapMessage.ShouldBeNull();
        var modelRow = view.ByModel.ShouldHaveSingleItem();
        modelRow.Provider.ShouldBe("fake");
        modelRow.Model.ShouldBe("secret-model");
        modelRow.Calls.ShouldBe(2);
        modelRow.EstimatedUsd.ShouldBe(2.7818m);
        view.ByDay.ShouldHaveSingleItem().Calls.ShouldBe(2);
    }

    [Fact]
    public async Task me_usage_surfaces_org_cap_banner_without_dollar_figures_only_when_hard_enforced()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var now = f.Clock.GetUtcNow();

        // Admin spends $20 today
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new ProviderCallRecord
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                ThreadId = fam.PJThread,
                TurnId = Guid.NewGuid(),
                PersonId = fam.Jeff,
                PersonResolved = true,
                Agent = "jules",
                Purpose = "turn",
                Provider = "fake",
                Model = "m",
                InputTokens = 2_000_000,
                OutputTokens = 0,
                CachedInputTokens = 0,
                At = now,
            });
            await s.SaveChangesAsync();
        }

        // Alert-only (EnforceHardCaps = false): Member B (Amanda, $0 spent) sees orgCapBlocked = false
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                dailyOrgCapUsd = 5m,
                alertThresholdPercent = 80,
                enforceHardCaps = false,
                overrides = new[]
                {
                    new { provider = "fake", model = "m", inputPerMillionUsd = 10m, cachedInputPerMillionUsd = 0m, outputPerMillionUsd = 0m },
                },
            }).ToUrl("/api/admin/cost-governance");
            s.StatusCodeShouldBe(200);
        });

        var softRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/me/usage?days=7");
            s.StatusCodeShouldBe(200);
        });
        var softView = JsonSerializer.Deserialize<MyUsageSummaryView>(await softRes.ReadAsTextAsync(), WebJson)!;
        softView.Days.ShouldBe(7);
        softView.TotalCalls.ShouldBe(0);
        softView.OrgCapBlocked.ShouldBeFalse();
        softView.OrgCapMessage.ShouldBeNull();

        // Hard enforcement ON: Amanda ($0 spent) sees orgCapBlocked = true and plain banner with ZERO dollar figures
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                dailyOrgCapUsd = 5m,
                alertThresholdPercent = 80,
                enforceHardCaps = true,
                overrides = new[]
                {
                    new { provider = "fake", model = "m", inputPerMillionUsd = 10m, cachedInputPerMillionUsd = 0m, outputPerMillionUsd = 0m },
                },
            }).ToUrl("/api/admin/cost-governance");
            s.StatusCodeShouldBe(200);
        });

        var hardRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/me/usage?days=365"); // within 1..366
            s.StatusCodeShouldBe(200);
        });
        var hardJson = await hardRes.ReadAsTextAsync();
        hardJson.ShouldNotContain("$");
        var hardView = JsonSerializer.Deserialize<MyUsageSummaryView>(hardJson, WebJson)!;
        hardView.Days.ShouldBe(365);
        hardView.MonthToDateUsd.ShouldBe(0m);
        hardView.OrgCapBlocked.ShouldBeTrue();
        hardView.OrgCapMessage.ShouldNotBeNullOrWhiteSpace();
        hardView.OrgCapMessage.ShouldNotContain("$");

        var maxRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/me/usage?days=999"); // clamped to 366
            s.StatusCodeShouldBe(200);
        });
        JsonSerializer.Deserialize<MyUsageSummaryView>(await maxRes.ReadAsTextAsync(), WebJson)!.Days.ShouldBe(366);

        var minRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/me/usage?days=0"); // clamped to 1
            s.StatusCodeShouldBe(200);
        });
        JsonSerializer.Deserialize<MyUsageSummaryView>(await minRes.ReadAsTextAsync(), WebJson)!.Days.ShouldBe(1);
    }
}
