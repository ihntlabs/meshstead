using Meshstead.Orgs;
using Shouldly;

namespace Meshstead.Core.Tests.Orgs;

public class CostGovernanceTests
{
    [Fact]
    public void pricing_catalog_resolves_builtin_free_override_and_unpriced_models()
    {
        var (sonnet, sonnetSrc) = ModelPricingCatalog.Resolve("anthropic", "claude-sonnet-4-20250514");
        sonnetSrc.ShouldBe("catalog");
        sonnet.ShouldNotBeNull().InputPerMillionUsd.ShouldBe(3.00m);
        sonnet.OutputPerMillionUsd.ShouldBe(15.00m);

        var (mini, miniSrc) = ModelPricingCatalog.Resolve("openai", "gpt-4o-mini-2024-07-18");
        miniSrc.ShouldBe("catalog");
        mini.ShouldNotBeNull().InputPerMillionUsd.ShouldBe(0.15m);

        var (local, localSrc) = ModelPricingCatalog.Resolve("ollama", "llama3.3");
        localSrc.ShouldBe("free");
        local.ShouldBe(ModelPricingCatalog.Zero);

        var (overrideRate, overrideSrc) = ModelPricingCatalog.Resolve("ollama", "llama3.3", [
            new ModelPriceOverride("ollama", "llama3.3", 0.50m, 0.10m, 1.00m),
        ]);
        overrideSrc.ShouldBe("override");
        overrideRate.ShouldNotBeNull().OutputPerMillionUsd.ShouldBe(1.00m);

        var (unknown, unknownSrc) = ModelPricingCatalog.Resolve("custom-vendor", "mystery-model-9");
        unknownSrc.ShouldBe("unpriced");
        unknown.ShouldBeNull();

        var (hydrogen, hydrogenSrc) = ModelPricingCatalog.Resolve("gemini", "gemini-4-hydrogen");
        hydrogenSrc.ShouldBe("catalog");
        hydrogen.ShouldNotBeNull();
        hydrogen.InputPerMillionUsd.ShouldBe(1.50m);
        hydrogen.CachedInputPerMillionUsd.ShouldBe(0.075m);
        hydrogen.OutputPerMillionUsd.ShouldBe(7.50m);

        var (carbon, carbonSrc) = ModelPricingCatalog.Resolve("gemini", "gemini-4-carbon");
        carbonSrc.ShouldBe("catalog");
        carbon.ShouldNotBeNull().InputPerMillionUsd.ShouldBe(4.00m);

        var (g31, g31Src) = ModelPricingCatalog.Resolve("gemini", "gemini-3.1-pro");
        g31Src.ShouldBe("catalog");
        g31.ShouldNotBeNull().InputPerMillionUsd.ShouldBe(2.00m);

        // 1M input with 800k cached (95% off) + 100k output on gemini-4-hydrogen:
        // 200k * $1.50 ($0.30) + 800k * $0.075 ($0.06) + 100k * $7.50 ($0.75) = $1.11
        ModelPricingCatalog.EstimateUsd(1_000_000, 800_000, 100_000, hydrogen).ShouldBe(1.11m);
    }

    [Fact]
    public void estimate_usd_discounts_cached_tokens_and_clamps_invalid_counts()
    {
        var rate = new ModelPriceRate(InputPerMillionUsd: 3.00m, CachedInputPerMillionUsd: 0.30m, OutputPerMillionUsd: 15.00m);

        // 1M total input with 800k cached -> 200k uncached ($0.60) + 800k cached ($0.24) + 100k output ($1.50) = $2.34
        ModelPricingCatalog.EstimateUsd(1_000_000, 800_000, 100_000, rate).ShouldBe(2.34m);

        // Cached > input clamps cleanly to all-cached without negative uncached cost
        ModelPricingCatalog.EstimateUsd(500_000, 900_000, 0, rate).ShouldBe(0.15m);
    }

    [Fact]
    public void evaluate_caps_emits_threshold_and_exceeded_alerts_for_org_and_person()
    {
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var cfg = new CostGovernanceConfig
        {
            OrgId = Guid.NewGuid(),
            DailyOrgCapUsd = 10m,
            MonthlyOrgCapUsd = 100m,
            MonthlyPerPersonCapUsd = 20m,
            AlertThresholdPercent = 80,
        };
        var byPerson = new Dictionary<Guid, decimal>
        {
            [alice] = 22m,
            [bob] = 16m,
        };

        var alerts = ModelPricingCatalog.EvaluateCaps(cfg, todayOrgUsd: 8.5m, monthOrgUsd: 105m, byPerson, new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));

        alerts.Count.ShouldBe(4);
        alerts.Single(a => a.Scope == "org_daily").Tier.ShouldBe("threshold");
        alerts.Single(a => a.Scope == "org_monthly").Tier.ShouldBe("exceeded");
        alerts.Single(a => a.Scope == "person_monthly" && a.PersonId == alice).Tier.ShouldBe("exceeded");
        alerts.Single(a => a.Scope == "person_monthly" && a.PersonId == bob).Tier.ShouldBe("threshold");
    }
}
