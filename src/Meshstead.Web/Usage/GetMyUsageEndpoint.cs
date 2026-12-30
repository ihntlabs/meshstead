using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Wolverine.Http;

namespace Meshstead.Web.Usage;

public sealed record PersonalSpendCapView(
    decimal? CapUsd,
    int AlertThresholdPercent,
    decimal CurrentUsd,
    decimal? RemainingUsd,
    decimal? PercentUsed,
    string Tier,
    bool Enforced,
    DateTimeOffset ResetsAtUtc);

public sealed record MyModelCostRow(
    string Provider,
    string Model,
    int Calls,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    decimal EstimatedUsd);

public sealed record MyDayCostRow(
    string Day,
    int Calls,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    decimal EstimatedUsd);

public sealed record MyUsageSummaryView(
    int Days,
    decimal TodayUsd,
    decimal MonthToDateUsd,
    decimal WindowUsd,
    int TotalCalls,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    PersonalSpendCapView PersonalCap,
    bool OrgCapBlocked,
    string? OrgCapMessage,
    IReadOnlyList<MyModelCostRow> ByModel,
    IReadOnlyList<MyDayCostRow> ByDay);

public static class GetMyUsageEndpoint
{
    public const int MinDays = 7;
    public const int MaxDays = 90;

    private sealed record CallEntry(
        DateTimeOffset At,
        string Provider,
        string Model,
        long InputTokens,
        long OutputTokens,
        long CachedInputTokens,
        int Calls);

    [WolverineGet("/api/me/usage")]
    public static async Task<MyUsageSummaryView> Get(
        IQuerySession session,
        [NotBody] Person caller,
        ISpendCapEnforcer spendCaps,
        IProviderPricingHints pricingHints,
        TimeProvider clock,
        CancellationToken ct,
        int days = 30)
    {
        days = Math.Clamp(days, MinDays, MaxDays);
        var now = clock.GetUtcNow();
        var todayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var monthStart = new DateTimeOffset(new DateTime(now.UtcDateTime.Year, now.UtcDateTime.Month, 1, 0, 0, 0, DateTimeKind.Utc));
        var resetsAtUtc = new DateTimeOffset(new DateTime(now.UtcDateTime.Year, now.UtcDateTime.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1));
        var windowStart = todayStart.AddDays(1 - days);
        var since = windowStart < monthStart ? windowStart : monthStart;

        var providerHints = await pricingHints.GetProviderHintsAsync(ct);

        var batch = session.CreateBatchQuery();
        var configTask = batch.Load<CostGovernanceConfig>(caller.OrgId);
        var turnCallsTask = batch.Query<ProviderCallRecord>()
            .Where(c => c.OrgId == caller.OrgId && c.PersonId == caller.Id && c.At >= since)
            .Select(c => new CallEntry(c.At, c.Provider, c.Model, c.InputTokens ?? 0, c.OutputTokens ?? 0, c.CachedInputTokens ?? 0, 1))
            .ToList();
        var bgCallsTask = batch.Query<BackgroundProviderCallRecord>()
            .Where(c => c.OrgId == caller.OrgId && c.PersonId == caller.Id && c.At >= since)
            .Select(c => new CallEntry(c.At, c.Provider, c.Model, c.InputTokens ?? 0, c.OutputTokens ?? 0, c.CachedInputTokens ?? 0, 1))
            .ToList();
        var rollupsTask = batch.Query<ProviderCallDailyRollup>()
            .Where(r => r.OrgId == caller.OrgId && r.PersonId == caller.Id && r.DayStartUtc >= since)
            .Select(r => new CallEntry(r.DayStartUtc, r.Provider, r.Model, r.InputTokens, r.OutputTokens, r.CachedInputTokens, r.Calls))
            .ToList();
        await batch.Execute(ct);

        var config = await configTask;
        var overrides = config?.Overrides;
        var allCalls = (await turnCallsTask)
            .Concat(await bgCallsTask)
            .Concat(await rollupsTask);

        var rateCache = new Dictionary<(string Provider, string Model), ModelPriceRate?>();
        ModelPriceRate? GetRate(string provider, string model)
        {
            var key = (provider, model);
            if (!rateCache.TryGetValue(key, out var rate))
            {
                providerHints.TryGetValue(provider ?? "", out var hint);
                (rate, _) = ModelPricingCatalog.Resolve(provider, model, overrides, hint?.Kind, hint?.BaseUrl);
                rateCache[key] = rate;
            }
            return rate;
        }

        decimal rawTodayUsd = 0m;
        decimal rawMonthToDateUsd = 0m;
        decimal rawWindowUsd = 0m;
        int totalCalls = 0;
        long totalInput = 0;
        long totalOutput = 0;
        long totalCached = 0;

        var modelBuckets = new Dictionary<(string Provider, string Model), (int Calls, long Input, long Output, long Cached, decimal Usd)>();
        var dayBuckets = new Dictionary<DateOnly, (int Calls, long Input, long Output, long Cached, decimal Usd)>();

        foreach (var call in allCalls)
        {
            var provider = call.Provider ?? "";
            var model = call.Model ?? "";
            var rate = GetRate(provider, model);
            var usd = ModelPricingCatalog.EstimateUsd(call.InputTokens, call.CachedInputTokens, call.OutputTokens, rate);

            if (call.At >= todayStart)
                rawTodayUsd += usd;
            if (call.At >= monthStart)
                rawMonthToDateUsd += usd;

            if (call.At >= windowStart)
            {
                rawWindowUsd += usd;
                totalCalls += call.Calls;
                totalInput += call.InputTokens;
                totalOutput += call.OutputTokens;
                totalCached += call.CachedInputTokens;

                var mKey = (provider, model);
                modelBuckets.TryGetValue(mKey, out var mb);
                modelBuckets[mKey] = (mb.Calls + call.Calls, mb.Input + call.InputTokens, mb.Output + call.OutputTokens, mb.Cached + call.CachedInputTokens, mb.Usd + usd);

                var day = DateOnly.FromDateTime(call.At.UtcDateTime);
                dayBuckets.TryGetValue(day, out var db);
                dayBuckets[day] = (db.Calls + call.Calls, db.Input + call.InputTokens, db.Output + call.OutputTokens, db.Cached + call.CachedInputTokens, db.Usd + usd);
            }
        }

        var todayUsd = ModelPricingCatalog.RoundUsd(rawTodayUsd);
        var monthToDateUsd = ModelPricingCatalog.RoundUsd(rawMonthToDateUsd);
        var windowUsd = ModelPricingCatalog.RoundUsd(rawWindowUsd);

        var byModel = modelBuckets
            .Select(kv => new MyModelCostRow(
                kv.Key.Provider,
                kv.Key.Model,
                kv.Value.Calls,
                kv.Value.Input,
                kv.Value.Output,
                kv.Value.Cached,
                ModelPricingCatalog.RoundUsd(kv.Value.Usd)))
            .OrderByDescending(r => r.EstimatedUsd)
            .ThenByDescending(r => r.Calls)
            .ThenBy(r => r.Provider, StringComparer.Ordinal)
            .ThenBy(r => r.Model, StringComparer.Ordinal)
            .ToList();

        var byDay = dayBuckets
            .OrderByDescending(kv => kv.Key)
            .Select(kv => new MyDayCostRow(
                kv.Key.ToString("yyyy-MM-dd"),
                kv.Value.Calls,
                kv.Value.Input,
                kv.Value.Output,
                kv.Value.Cached,
                ModelPricingCatalog.RoundUsd(kv.Value.Usd)))
            .ToList();

        var capUsd = config?.MonthlyPerPersonCapUsd is { } c and > 0m ? c : (decimal?)null;
        var threshold = Math.Clamp(
            config?.AlertThresholdPercent ?? CostGovernanceConfig.DefaultAlertThresholdPercent,
            CostGovernanceConfig.MinAlertThresholdPercent,
            CostGovernanceConfig.MaxAlertThresholdPercent);

        PersonalSpendCapView personalCap;
        if (capUsd is { } cap)
        {
            var remainingUsd = Math.Max(0m, ModelPricingCatalog.RoundUsd(cap - monthToDateUsd));
            var percentUsed = Math.Round((monthToDateUsd / cap) * 100m, 1, MidpointRounding.AwayFromZero);
            var tier = monthToDateUsd >= cap ? "exceeded" : percentUsed >= threshold ? "threshold" : "ok";
            personalCap = new PersonalSpendCapView(cap, threshold, monthToDateUsd, remainingUsd, percentUsed, tier, config!.EnforceHardCaps, resetsAtUtc);
        }
        else
        {
            personalCap = new PersonalSpendCapView(null, threshold, monthToDateUsd, null, null, "none", false, resetsAtUtc);
        }

        var orgStatus = await spendCaps.CheckOrgHardCapStatusAsync(caller.OrgId, ct);

        return new MyUsageSummaryView(
            days,
            todayUsd,
            monthToDateUsd,
            windowUsd,
            totalCalls,
            totalInput,
            totalOutput,
            totalCached,
            personalCap,
            orgStatus.Blocked,
            orgStatus.Blocked ? orgStatus.MemberNotice : null,
            byModel,
            byDay);
    }
}
