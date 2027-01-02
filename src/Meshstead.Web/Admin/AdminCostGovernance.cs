using System.Globalization;
using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record ModelCostRow(
    string Provider,
    string Model,
    int Calls,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    decimal EstimatedUsd,
    string RateSource,
    decimal? InputPerMillionUsd,
    decimal? CachedInputPerMillionUsd,
    decimal? OutputPerMillionUsd);

public sealed record PersonCostRow(
    Guid? PersonId,
    string OwnerName,
    int Calls,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    decimal EstimatedUsd);

public sealed record DayCostRow(
    DateOnly Day,
    int Calls,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    decimal EstimatedUsd);

public sealed record SpendCapAlertRow(
    string Scope,
    string Tier,
    Guid? PersonId,
    string? OwnerName,
    decimal CurrentUsd,
    decimal CapUsd,
    decimal PercentUsed);

public sealed record AdminCostSummaryView(
    int Days,
    decimal TodayUsd,
    decimal MonthToDateUsd,
    decimal WindowUsd,
    IReadOnlyList<ModelCostRow> ByModel,
    IReadOnlyList<PersonCostRow> ByPerson,
    IReadOnlyList<DayCostRow> ByDay,
    IReadOnlyList<SpendCapAlertRow> ActiveAlerts);

public sealed record ModelPriceOverrideView(
    string Provider,
    string Model,
    decimal InputPerMillionUsd,
    decimal CachedInputPerMillionUsd,
    decimal OutputPerMillionUsd)
{
    public static ModelPriceOverrideView Of(ModelPriceOverride o) =>
        new(o.Provider, o.Model, o.InputPerMillionUsd, o.CachedInputPerMillionUsd, o.OutputPerMillionUsd);
}

public sealed record CostGovernanceView(
    decimal? DailyOrgCapUsd,
    decimal? MonthlyOrgCapUsd,
    decimal? MonthlyPerPersonCapUsd,
    int AlertThresholdPercent,
    IReadOnlyList<ModelPriceOverrideView> Overrides,
    DateTimeOffset? UpdatedAt,
    Guid? UpdatedBy,
    bool EnforceHardCaps = false)
{
    public static CostGovernanceView Of(CostGovernanceConfig? config) => config is null
        ? new(null, null, null, CostGovernanceConfig.DefaultAlertThresholdPercent, [], null, null, false)
        : new(
            config.DailyOrgCapUsd,
            config.MonthlyOrgCapUsd,
            config.MonthlyPerPersonCapUsd,
            config.AlertThresholdPercent,
            [.. config.Overrides.Select(ModelPriceOverrideView.Of)],
            config.UpdatedAt == default ? null : config.UpdatedAt,
            config.UpdatedBy == Guid.Empty ? null : config.UpdatedBy,
            config.EnforceHardCaps);
}

public sealed record PutCostGovernanceRequest(
    decimal? DailyOrgCapUsd = null,
    decimal? MonthlyOrgCapUsd = null,
    decimal? MonthlyPerPersonCapUsd = null,
    int AlertThresholdPercent = CostGovernanceConfig.DefaultAlertThresholdPercent,
    IReadOnlyList<ModelPriceOverrideView>? Overrides = null,
    bool EnforceHardCaps = false);

internal static class CostComputation
{
    public sealed record CallEntry(
        DateTimeOffset At,
        Guid? PersonId,
        string Provider,
        string Model,
        long InputTokens,
        long OutputTokens,
        long CachedInputTokens,
        int Calls = 1);

    public static async Task<(Organization? Org, CostGovernanceConfig? Config, Dictionary<Guid, string> People, List<CallEntry> Calls)> LoadOrgUsageAsync(
        IQuerySession session,
        Guid orgId,
        DateTimeOffset since,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var orgTask = batch.Load<Organization>(orgId);
        var configTask = batch.Load<CostGovernanceConfig>(orgId);
        var peopleTask = batch.Query<Person>()
            .Where(p => p.OrgId == orgId)
            .Select(p => new { p.Id, p.DisplayName })
            .ToList();
        var turnCallsTask = batch.Query<ProviderCallRecord>()
            .Where(c => c.OrgId == orgId && c.At >= since)
            .Select(c => new CallEntry(c.At, c.PersonId, c.Provider, c.Model, c.InputTokens ?? 0, c.OutputTokens ?? 0, c.CachedInputTokens ?? 0, 1))
            .ToList();
        var bgCallsTask = batch.Query<BackgroundProviderCallRecord>()
            .Where(c => c.OrgId == orgId && c.At >= since)
            .Select(c => new CallEntry(c.At, c.PersonId, c.Provider, c.Model, c.InputTokens ?? 0, c.OutputTokens ?? 0, c.CachedInputTokens ?? 0, 1))
            .ToList();
        var rollupsTask = batch.Query<ProviderCallDailyRollup>()
            .Where(r => r.OrgId == orgId && r.DayStartUtc >= since)
            .Select(r => new CallEntry(r.DayStartUtc, r.PersonId, r.Provider, r.Model, r.InputTokens, r.OutputTokens, r.CachedInputTokens, r.Calls))
            .ToList();
        await batch.Execute(ct);

        var people = (await peopleTask).ToDictionary(p => p.Id, p => p.DisplayName);
        var calls = (await turnCallsTask).Concat(await bgCallsTask).Concat(await rollupsTask).ToList();
        return (await orgTask, await configTask, people, calls);
    }

    public static AdminCostSummaryView BuildSummary(
        int days,
        DateTimeOffset nowUtc,
        CostGovernanceConfig? config,
        IReadOnlyDictionary<Guid, string> people,
        IReadOnlyList<CallEntry> allCalls,
        IReadOnlyDictionary<string, ProviderPricingHint>? providerHints = null)
    {
        var todayStart = new DateTimeOffset(nowUtc.UtcDateTime.Date, TimeSpan.Zero);
        var monthStart = new DateTimeOffset(new DateTime(nowUtc.UtcDateTime.Year, nowUtc.UtcDateTime.Month, 1, 0, 0, 0, DateTimeKind.Utc));
        var windowStart = todayStart.AddDays(1 - days);

        var overrides = config?.Overrides;
        var rateCache = new Dictionary<(string Provider, string Model), (ModelPriceRate? Rate, string Source)>();
        (ModelPriceRate? Rate, string Source) GetRate(string provider, string model)
        {
            var key = (provider, model);
            if (!rateCache.TryGetValue(key, out var found))
            {
                ProviderPricingHint? hint = null;
                providerHints?.TryGetValue(provider ?? "", out hint);
                found = ModelPricingCatalog.Resolve(provider, model, overrides, hint?.Kind, hint?.BaseUrl);
                rateCache[key] = found;
            }
            return found;
        }

        decimal todayUsd = 0m;
        decimal monthUsd = 0m;
        decimal windowUsd = 0m;
        var monthByPerson = new Dictionary<Guid, decimal>();
        var windowCalls = new List<(CallEntry Call, decimal Usd, ModelPriceRate? Rate, string Source)>();

        foreach (var call in allCalls)
        {
            var (rate, source) = GetRate(call.Provider, call.Model);
            var usd = ModelPricingCatalog.EstimateUsd(call.InputTokens, call.CachedInputTokens, call.OutputTokens, rate);

            if (call.At >= todayStart)
                todayUsd += usd;
            if (call.At >= monthStart)
            {
                monthUsd += usd;
                if (call.PersonId is { } pid && pid != Guid.Empty)
                {
                    monthByPerson.TryGetValue(pid, out var cur);
                    monthByPerson[pid] = cur + usd;
                }
            }
            if (call.At >= windowStart)
            {
                windowUsd += usd;
                windowCalls.Add((call, usd, rate, source));
            }
        }

        var byModel = windowCalls
            .GroupBy(x => (x.Call.Provider, x.Call.Model))
            .Select(g =>
            {
                var first = g.First();
                return new ModelCostRow(
                    g.Key.Provider,
                    g.Key.Model,
                    g.Sum(x => x.Call.Calls),
                    g.Sum(x => x.Call.InputTokens),
                    g.Sum(x => x.Call.OutputTokens),
                    g.Sum(x => x.Call.CachedInputTokens),
                    RoundUsd(g.Sum(x => x.Usd)),
                    first.Source,
                    first.Rate?.InputPerMillionUsd,
                    first.Rate?.CachedInputPerMillionUsd,
                    first.Rate?.OutputPerMillionUsd);
            })
            .OrderByDescending(r => r.EstimatedUsd)
            .ThenByDescending(r => r.Calls)
            .ThenBy(r => r.Provider, StringComparer.Ordinal)
            .ThenBy(r => r.Model, StringComparer.Ordinal)
            .ToList();

        var byPerson = windowCalls
            .GroupBy(x => x.Call.PersonId)
            .Select(g =>
            {
                var name = g.Key is { } pid && pid != Guid.Empty
                    ? (people.TryGetValue(pid, out var dn) ? dn : "Former member")
                    : "System / background";
                return new PersonCostRow(
                    g.Key,
                    name,
                    g.Sum(x => x.Call.Calls),
                    g.Sum(x => x.Call.InputTokens),
                    g.Sum(x => x.Call.OutputTokens),
                    g.Sum(x => x.Call.CachedInputTokens),
                    RoundUsd(g.Sum(x => x.Usd)));
            })
            .OrderByDescending(r => r.EstimatedUsd)
            .ThenByDescending(r => r.Calls)
            .ThenBy(r => r.OwnerName, StringComparer.Ordinal)
            .ToList();

        var byDay = windowCalls
            .GroupBy(x => DateOnly.FromDateTime(x.Call.At.UtcDateTime))
            .Select(g => new DayCostRow(
                g.Key,
                g.Sum(x => x.Call.Calls),
                g.Sum(x => x.Call.InputTokens),
                g.Sum(x => x.Call.OutputTokens),
                g.Sum(x => x.Call.CachedInputTokens),
                RoundUsd(g.Sum(x => x.Usd))))
            .OrderByDescending(r => r.Day)
            .ToList();

        var evals = ModelPricingCatalog.EvaluateCaps(config, RoundUsd(todayUsd), RoundUsd(monthUsd), monthByPerson, nowUtc);
        var alerts = evals.Select(a => new SpendCapAlertRow(
            a.Scope,
            a.Tier,
            a.PersonId,
            a.PersonId is { } pid ? (people.TryGetValue(pid, out var dn) ? dn : "Former member") : null,
            RoundUsd(a.CurrentUsd),
            a.CapUsd,
            a.PercentUsed)).ToList();

        return new AdminCostSummaryView(
            days,
            RoundUsd(todayUsd),
            RoundUsd(monthUsd),
            RoundUsd(windowUsd),
            byModel,
            byPerson,
            byDay,
            alerts);
    }

    public static decimal RoundUsd(decimal value) => Math.Round(value, 4, MidpointRounding.AwayFromZero);
}

public static class GetAdminCostSummaryEndpoint
{
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/cost-summary")]
    public static async Task<AdminCostSummaryView> Get(
        IQuerySession session,
        [NotBody] Person caller,
        IProviderPricingHints pricingHints,
        TimeProvider clock,
        CancellationToken ct,
        int days = 30)
    {
        days = Math.Clamp(days, AdminUsageEndpoint.MinDays, AdminUsageEndpoint.MaxDays);
        var now = clock.GetUtcNow();
        var todayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var monthStart = new DateTimeOffset(new DateTime(now.UtcDateTime.Year, now.UtcDateTime.Month, 1, 0, 0, 0, DateTimeKind.Utc));
        var windowStart = todayStart.AddDays(1 - days);
        var since = windowStart < monthStart ? windowStart : monthStart;

        var providerHints = await pricingHints.GetProviderHintsAsync(ct);
        var (_, config, people, calls) = await CostComputation.LoadOrgUsageAsync(session, caller.OrgId, since, ct);
        return CostComputation.BuildSummary(days, now, config, people, calls, providerHints);
    }
}

public static class GetCostGovernanceEndpoint
{
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/cost-governance")]
    public static async Task<CostGovernanceView> Get(
        IQuerySession session,
        [NotBody] Person caller,
        CancellationToken ct)
    {
        var config = await session.LoadAsync<CostGovernanceConfig>(caller.OrgId, ct);
        return CostGovernanceView.Of(config);
    }
}

public static class PutCostGovernanceEndpoint
{
    public sealed record LoadedGovernance(CostGovernanceConfig? Existing);

    public static async Task<LoadedGovernance> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var existing = await session.LoadAsync<CostGovernanceConfig>(caller.OrgId, ct);
        return new LoadedGovernance(existing);
    }

    public static ProblemDetails Validate(
        PutCostGovernanceRequest cmd,
        [NotBody] LoadedGovernance loaded)
    {
        if (cmd is null)
            return Refusals.BadRequest("Request body is required.");

        if (cmd.DailyOrgCapUsd is { } daily && (daily <= 0m || daily > CostGovernanceConfig.MaxCapUsd))
            return Refusals.BadRequest($"Daily org cap must be between $0.01 and ${CostGovernanceConfig.MaxCapUsd:N0}.");
        if (cmd.MonthlyOrgCapUsd is { } monthly && (monthly <= 0m || monthly > CostGovernanceConfig.MaxCapUsd))
            return Refusals.BadRequest($"Monthly org cap must be between $0.01 and ${CostGovernanceConfig.MaxCapUsd:N0}.");
        if (cmd.MonthlyPerPersonCapUsd is { } perPerson && (perPerson <= 0m || perPerson > CostGovernanceConfig.MaxCapUsd))
            return Refusals.BadRequest($"Monthly per-member cap must be between $0.01 and ${CostGovernanceConfig.MaxCapUsd:N0}.");

        if (cmd.EnforceHardCaps
            && cmd.DailyOrgCapUsd is not > 0m
            && cmd.MonthlyOrgCapUsd is not > 0m
            && cmd.MonthlyPerPersonCapUsd is not > 0m)
            return Refusals.BadRequest("Set at least one daily or monthly USD cap before enabling hard cap enforcement.");

        if (cmd.AlertThresholdPercent is < CostGovernanceConfig.MinAlertThresholdPercent or > CostGovernanceConfig.MaxAlertThresholdPercent)
            return Refusals.BadRequest($"Alert threshold must be between {CostGovernanceConfig.MinAlertThresholdPercent}% and {CostGovernanceConfig.MaxAlertThresholdPercent}%.");

        if (cmd.Overrides is { Count: > CostGovernanceConfig.MaxOverrides })
            return Refusals.BadRequest($"At most {CostGovernanceConfig.MaxOverrides} model price overrides are allowed.");

        var seen = new HashSet<(string Provider, string Model)>();
        if (cmd.Overrides is not null)
        {
            foreach (var ov in cmd.Overrides)
            {
                var p = (ov.Provider ?? "").Trim();
                var m = (ov.Model ?? "").Trim();
                if (p.Length is 0 or > 100 || m.Length is 0 or > 120)
                    return Refusals.BadRequest("Each override must specify a provider and model.");
                if (ov.InputPerMillionUsd is < 0m or > CostGovernanceConfig.MaxRatePerMillionUsd
                    || ov.CachedInputPerMillionUsd is < 0m or > CostGovernanceConfig.MaxRatePerMillionUsd
                    || ov.OutputPerMillionUsd is < 0m or > CostGovernanceConfig.MaxRatePerMillionUsd)
                    return Refusals.BadRequest($"Model rates must be between $0 and ${CostGovernanceConfig.MaxRatePerMillionUsd:N0} per 1M tokens.");
                if (!seen.Add((p.ToLowerInvariant(), m.ToLowerInvariant())))
                    return Refusals.BadRequest($"Duplicate price override for {p}/{m}.");
            }
        }

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/cost-governance")]
    public static (CostGovernanceView, IStorageAction<CostGovernanceConfig>, Insert<OrgAudit>, OutgoingMessages) Put(
        PutCostGovernanceRequest cmd,
        [NotBody] Person caller,
        [NotBody] LoadedGovernance loaded,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var config = loaded.Existing ?? new CostGovernanceConfig { OrgId = caller.OrgId };
        config.DailyOrgCapUsd = cmd.DailyOrgCapUsd;
        config.MonthlyOrgCapUsd = cmd.MonthlyOrgCapUsd;
        config.MonthlyPerPersonCapUsd = cmd.MonthlyPerPersonCapUsd;
        config.AlertThresholdPercent = cmd.AlertThresholdPercent;
        config.EnforceHardCaps = cmd.EnforceHardCaps;
        config.Overrides = (cmd.Overrides ?? [])
            .Select(o => new ModelPriceOverride(
                o.Provider.Trim(),
                o.Model.Trim(),
                o.InputPerMillionUsd,
                o.CachedInputPerMillionUsd,
                o.OutputPerMillionUsd))
            .ToList();
        config.UpdatedAt = now;
        config.UpdatedBy = caller.Id;

        var audit = OrgAudit.Of(caller.OrgId, OrgAuditKind.CostGovernanceUpdated, caller.Id, now);
        var outgoing = new OutgoingMessages { new CheckOrgSpendAlert(caller.OrgId) };

        return (CostGovernanceView.Of(config), Storage.Store(config), Storage.Insert(audit), outgoing);
    }
}

public static class CheckOrgSpendAlertHandler
{
    [Transactional]
    public static async Task<OutgoingMessages> Handle(
        CheckOrgSpendAlert cmd,
        IQuerySession session,
        IProviderPricingHints pricingHints,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (cmd.OrgId == Guid.Empty)
        {
            var configs = await session.Query<CostGovernanceConfig>().ToListAsync(ct);
            var sweep = new OutgoingMessages();
            foreach (var cfg in configs)
            {
                if (cfg.HasAnyCap)
                    sweep.Add(new CheckOrgSpendAlert(cfg.OrgId));
            }
            return sweep;
        }

        var now = clock.GetUtcNow();
        var monthStart = new DateTimeOffset(new DateTime(now.UtcDateTime.Year, now.UtcDateTime.Month, 1, 0, 0, 0, DateTimeKind.Utc));
        var providerHints = await pricingHints.GetProviderHintsAsync(ct);
        var (org, config, people, calls) = await CostComputation.LoadOrgUsageAsync(session, cmd.OrgId, monthStart, ct);
        if (org is null || config is null || !config.HasAnyCap)
            return [];

        var summary = CostComputation.BuildSummary(30, now, config, people, calls, providerHints);
        if (summary.ActiveAlerts.Count == 0)
            return [];

        var dayKey = DateOnly.FromDateTime(now.UtcDateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var monthKey = now.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var orgName = string.IsNullOrWhiteSpace(org.Name) ? "Meshstead" : org.Name.Trim();

        var outgoing = new OutgoingMessages();
        foreach (var alert in summary.ActiveAlerts)
        {
            var periodKey = alert.Scope == "org_daily" ? dayKey : monthKey;
            var isEnforcedExceeded = config.EnforceHardCaps && alert.Tier == "exceeded";
            var tierKey = isEnforcedExceeded ? "exceeded:enforced" : alert.Tier;
            var alertKey = alert.PersonId is { } pid
                ? $"spend-cap:{alert.Scope}:{tierKey}:{periodKey}:{pid:N}"
                : $"spend-cap:{alert.Scope}:{tierKey}:{periodKey}";

            var scopeLabel = alert.Scope switch
            {
                "org_daily" => "daily organization",
                "org_monthly" => "monthly organization",
                "person_monthly" => $"monthly member ({alert.OwnerName ?? "Member"})",
                _ => alert.Scope,
            };
            var statusLabel = alert.Tier == "exceeded" ? "exceeded" : $"reached {alert.PercentUsed:0.#}% of";
            var subject = isEnforcedExceeded
                ? $"[{orgName}] Hard spend cap reached: {scopeLabel} paid models paused"
                : $"[{orgName}] Spend cap alert: {scopeLabel} budget {statusLabel}";
            var enforcementLine = isEnforcedExceeded
                ? "Hard cap enforcement is active: paid model calls for this scope are paused until the period resets (free local models remain available).\n\n"
                : "";
            var body = $"Estimated LLM spend for {scopeLabel} has {statusLabel} its configured cap.\n\n"
                + enforcementLine
                + $"Current estimated spend: ${alert.CurrentUsd:0.00}\n"
                + $"Configured cap: ${alert.CapUsd:0.00}\n"
                + $"Usage: {alert.PercentUsed:0.#}%\n\n"
                + "Review model usage and cost governance settings in Admin -> Usage.";

            outgoing.Add(new SendAdminOperationalAlert(cmd.OrgId, alertKey, subject, body));
        }

        return outgoing;
    }
}
