namespace Meshstead.Orgs;

/// <summary>Per-1M-token USD pricing for a single model.</summary>
public sealed record ModelPriceRate(
    decimal InputPerMillionUsd,
    decimal CachedInputPerMillionUsd,
    decimal OutputPerMillionUsd);

/// <summary>Admin-configured rate override for a specific provider/model pair (USD per 1M tokens).</summary>
public sealed record ModelPriceOverride(
    string Provider,
    string Model,
    decimal InputPerMillionUsd,
    decimal CachedInputPerMillionUsd,
    decimal OutputPerMillionUsd);

/// <summary>Organization spend caps, alert threshold, and custom model price overrides.</summary>
public sealed class CostGovernanceConfig
{
    public const int DefaultAlertThresholdPercent = 80;
    public const int MinAlertThresholdPercent = 10;
    public const int MaxAlertThresholdPercent = 100;
    public const int MaxOverrides = 100;
    public const decimal MaxCapUsd = 1_000_000m;
    public const decimal MaxRatePerMillionUsd = 10_000m;

    public Guid OrgId { get; set; }
    public decimal? DailyOrgCapUsd { get; set; }
    public decimal? MonthlyOrgCapUsd { get; set; }
    public decimal? MonthlyPerPersonCapUsd { get; set; }
    public int AlertThresholdPercent { get; set; } = DefaultAlertThresholdPercent;
    public List<ModelPriceOverride> Overrides { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; }
    public Guid UpdatedBy { get; set; }
    public bool EnforceHardCaps { get; set; }

    public bool HasAnyCap =>
        DailyOrgCapUsd is > 0m || MonthlyOrgCapUsd is > 0m || MonthlyPerPersonCapUsd is > 0m;

    public bool IsHardCapActive => EnforceHardCaps && HasAnyCap;
}

/// <summary>One active spend cap alert for an org or member.</summary>
public sealed record SpendCapEvaluation(
    string Scope,
    string Tier,
    string PeriodKey,
    Guid? PersonId,
    decimal CurrentUsd,
    decimal CapUsd,
    decimal PercentUsed);

/// <summary>
/// Built-in model token pricing catalog (USD per 1M tokens) plus override resolution and spend-cap evaluation.
/// </summary>
public static class ModelPricingCatalog
{
    public static readonly ModelPriceRate Zero = new(0m, 0m, 0m);

    private static readonly HashSet<string> FreeProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "ollama",
        "lmstudio",
        "echo",
        "chatgpt-account",
        "chatgpt",
    };

    // Ordered from most specific prefix to least specific so e.g. gpt-4o-mini matches before gpt-4o.
    private static readonly (string Prefix, ModelPriceRate Rate)[] BuiltInPrefixes =
    [
        // Anthropic Claude 4 / 3.7 / 3.5 / 3
        ("claude-opus-4", new(15.00m, 1.50m, 75.00m)),
        ("claude-4-opus", new(15.00m, 1.50m, 75.00m)),
        ("claude-sonnet-4", new(3.00m, 0.30m, 15.00m)),
        ("claude-4-sonnet", new(3.00m, 0.30m, 15.00m)),
        ("claude-3-7-sonnet", new(3.00m, 0.30m, 15.00m)),
        ("claude-3.7-sonnet", new(3.00m, 0.30m, 15.00m)),
        ("claude-3-5-sonnet", new(3.00m, 0.30m, 15.00m)),
        ("claude-3.5-sonnet", new(3.00m, 0.30m, 15.00m)),
        ("claude-haiku-4", new(0.80m, 0.08m, 4.00m)),
        ("claude-3-5-haiku", new(0.80m, 0.08m, 4.00m)),
        ("claude-3.5-haiku", new(0.80m, 0.08m, 4.00m)),
        ("claude-3-opus", new(15.00m, 1.50m, 75.00m)),
        ("claude-3-sonnet", new(3.00m, 0.30m, 15.00m)),
        ("claude-3-haiku", new(0.25m, 0.03m, 1.25m)),

        // OpenAI GPT-5 / GPT-4.1 / GPT-4o / o3 / o4-mini
        ("gpt-5-mini", new(0.25m, 0.025m, 2.00m)),
        ("gpt-5-nano", new(0.05m, 0.005m, 0.40m)),
        ("gpt-5", new(1.25m, 0.125m, 10.00m)),
        ("gpt-4.1-mini", new(0.40m, 0.10m, 1.60m)),
        ("gpt-4.1-nano", new(0.10m, 0.025m, 0.40m)),
        ("gpt-4.1", new(2.00m, 0.50m, 8.00m)),
        ("gpt-4o-mini", new(0.15m, 0.075m, 0.60m)),
        ("gpt-4o", new(2.50m, 1.25m, 10.00m)),
        ("o4-mini", new(1.10m, 0.275m, 4.40m)),
        ("o3-mini", new(1.10m, 0.275m, 4.40m)),
        ("o3", new(2.00m, 0.50m, 8.00m)),

        // Google Gemini 4 / 3 / 2.5 / 2.0
        ("gemini-4-carbon", new(4.00m, 0.20m, 20.00m)),
        ("gemini-4-argon", new(4.00m, 0.20m, 20.00m)),
        ("gemini-4-neon", new(3.00m, 0.15m, 15.00m)),
        ("gemini-4-hydrogen", new(1.50m, 0.075m, 7.50m)),
        ("gemini-3.8-flash", new(0.75m, 0.075m, 3.75m)),
        ("gemini-3.5-flash-lite", new(0.30m, 0.03m, 2.50m)),
        ("gemini-3.1-pro", new(2.00m, 0.20m, 12.00m)),
        ("gemini-3-pro", new(2.00m, 0.20m, 12.00m)),
        ("gemini-3-flash", new(0.50m, 0.05m, 3.00m)),
        ("gemini-2.5-pro", new(1.25m, 0.3125m, 10.00m)),
        ("gemini-2.5-flash-lite", new(0.10m, 0.025m, 0.40m)),
        ("gemini-2.5-flash", new(0.30m, 0.075m, 2.50m)),
        ("gemini-2.0-flash", new(0.10m, 0.025m, 0.40m)),

        // DeepSeek V3 / R1
        ("deepseek-reasoner", new(0.55m, 0.14m, 2.19m)),
        ("deepseek-r1", new(0.55m, 0.14m, 2.19m)),
        ("deepseek-chat", new(0.27m, 0.07m, 1.10m)),
        ("deepseek-v3", new(0.27m, 0.07m, 1.10m)),
        ("deepseek", new(0.27m, 0.07m, 1.10m)),

        // xAI Grok
        ("grok-3-mini", new(0.30m, 0.075m, 0.50m)),
        ("grok-3", new(3.00m, 0.75m, 15.00m)),
        ("grok-4", new(3.00m, 0.75m, 15.00m)),
        ("grok", new(3.00m, 0.75m, 15.00m)),

        // Mistral
        ("mistral-large", new(2.00m, 0.50m, 6.00m)),
        ("mistral-small", new(0.10m, 0.025m, 0.30m)),
        ("ministral", new(0.10m, 0.025m, 0.30m)),

        // Groq / Llama defaults
        ("llama-3.3-70b", new(0.59m, 0.30m, 0.79m)),
        ("llama-3.1-70b", new(0.59m, 0.30m, 0.79m)),
        ("llama-3.1-8b", new(0.05m, 0.025m, 0.08m)),
        ("llama-3-8b", new(0.05m, 0.025m, 0.08m)),
    ];

    public static decimal RoundUsd(decimal value) =>
        Math.Round(value, 4, MidpointRounding.AwayFromZero);

    public static bool IsFreeTransportOrKind(string? slugOrKind)
    {
        if (string.IsNullOrWhiteSpace(slugOrKind)) return false;
        var k = slugOrKind.Trim();
        return FreeProviders.Contains(k)
            || string.Equals(k, "browser", StringComparison.OrdinalIgnoreCase)
            || string.Equals(k, "edge", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsFreeCall(
        string? provider,
        string? model,
        IReadOnlyList<ModelPriceOverride>? overrides = null,
        string? providerKind = null,
        string? providerBaseUrl = null)
    {
        var p = (provider ?? "").Trim();
        var m = (model ?? "").Trim();

        // 1. Explicit admin override always wins ($0/0/0 => free; any rate > 0 => paid).
        if (FindOverride(p, m, overrides) is { } ov)
        {
            return ov.InputPerMillionUsd <= 0m
                && ov.CachedInputPerMillionUsd <= 0m
                && ov.OutputPerMillionUsd <= 0m;
        }

        // 2. Built-in free provider slugs, resolved provider kinds, or free browser/edge voice transports.
        if (IsFreeTransportOrKind(p) || IsFreeTransportOrKind(providerKind))
            return true;

        // 3. Local loopback / container host-gateway / literal RFC1918 LAN URL — regardless of providerKind
        // ("openai-compatible", "openai-custom", "provider", "jev", "gemini-provider", etc.).
        if (Meshstead.Providers.LocalProviderUrlPolicy.IsAllowedLocalProviderUrl(providerBaseUrl))
            return true;

        return false;
    }

    public static (ModelPriceRate? Rate, string Source) Resolve(
        string? provider,
        string? model,
        IReadOnlyList<ModelPriceOverride>? overrides = null,
        string? providerKind = null,
        string? providerBaseUrl = null)
    {
        var p = (provider ?? "").Trim();
        var m = (model ?? "").Trim();

        if (FindOverride(p, m, overrides) is { } ov)
            return (new ModelPriceRate(ov.InputPerMillionUsd, ov.CachedInputPerMillionUsd, ov.OutputPerMillionUsd), "override");

        if (IsFreeTransportOrKind(p)
            || IsFreeTransportOrKind(providerKind)
            || Meshstead.Providers.LocalProviderUrlPolicy.IsAllowedLocalProviderUrl(providerBaseUrl))
            return (Zero, "free");

        var normalized = NormalizeModel(m);
        if (!string.IsNullOrEmpty(normalized))
        {
            foreach (var (prefix, rate) in BuiltInPrefixes)
            {
                if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return (rate, "catalog");
            }
        }

        if (string.Equals(p, "groq", StringComparison.OrdinalIgnoreCase))
            return (new ModelPriceRate(0.20m, 0.10m, 0.40m), "catalog");
        if (string.Equals(p, "mistral", StringComparison.OrdinalIgnoreCase))
            return (new ModelPriceRate(0.25m, 0.06m, 0.75m), "catalog");
        if (string.Equals(p, "xai", StringComparison.OrdinalIgnoreCase))
            return (new ModelPriceRate(3.00m, 0.75m, 15.00m), "catalog");

        return (null, "unpriced");
    }

    public static decimal EstimateUsd(long inputTokens, long cachedInputTokens, long outputTokens, ModelPriceRate? rate)
    {
        if (rate is null)
            return 0m;

        var totalInput = Math.Max(0L, inputTokens);
        var cached = Math.Clamp(cachedInputTokens, 0L, totalInput);
        var uncachedInput = totalInput - cached;
        var output = Math.Max(0L, outputTokens);

        const decimal million = 1_000_000m;
        var usd = (uncachedInput * rate.InputPerMillionUsd
            + cached * rate.CachedInputPerMillionUsd
            + output * rate.OutputPerMillionUsd) / million;
        return Math.Round(usd, 6, MidpointRounding.AwayFromZero);
    }

    public static List<SpendCapEvaluation> EvaluateCaps(
        CostGovernanceConfig? config,
        decimal todayOrgUsd,
        decimal monthOrgUsd,
        IReadOnlyDictionary<Guid, decimal> monthByPersonUsd,
        DateTimeOffset nowUtc)
    {
        if (config is null || !config.HasAnyCap)
            return [];

        var threshold = Math.Clamp(config.AlertThresholdPercent, CostGovernanceConfig.MinAlertThresholdPercent, CostGovernanceConfig.MaxAlertThresholdPercent);
        var alerts = new List<SpendCapEvaluation>();
        var dayKey = DateOnly.FromDateTime(nowUtc.UtcDateTime).ToString("yyyy-MM-dd");
        var monthKey = nowUtc.UtcDateTime.ToString("yyyy-MM");

        TryAdd("org_daily", dayKey, null, todayOrgUsd, config.DailyOrgCapUsd, threshold, alerts);
        TryAdd("org_monthly", monthKey, null, monthOrgUsd, config.MonthlyOrgCapUsd, threshold, alerts);

        if (config.MonthlyPerPersonCapUsd is { } personCap and > 0m)
        {
            foreach (var (personId, spend) in monthByPersonUsd.OrderByDescending(kv => kv.Value))
                TryAdd("person_monthly", monthKey, personId, spend, personCap, threshold, alerts);
        }

        return alerts;
    }

    private static void TryAdd(
        string scope,
        string periodKey,
        Guid? personId,
        decimal currentUsd,
        decimal? capUsd,
        int thresholdPercent,
        List<SpendCapEvaluation> target)
    {
        if (capUsd is not { } cap || cap <= 0m)
            return;

        var rounded = RoundUsd(currentUsd);
        var pct = Math.Round((rounded / cap) * 100m, 1, MidpointRounding.AwayFromZero);
        if (rounded >= cap)
            target.Add(new SpendCapEvaluation(scope, "exceeded", periodKey, personId, rounded, cap, pct));
        else if (pct >= thresholdPercent)
            target.Add(new SpendCapEvaluation(scope, "threshold", periodKey, personId, rounded, cap, pct));
    }

    private static ModelPriceOverride? FindOverride(
        string provider,
        string model,
        IReadOnlyList<ModelPriceOverride>? overrides)
    {
        if (overrides is not { Count: > 0 })
            return null;

        ModelPriceOverride? best = null;
        var bestScore = -1;
        foreach (var ov in overrides)
        {
            if (!Matches(ov.Provider, provider) || !Matches(ov.Model, model))
                continue;

            var pExact = !IsWildcard(ov.Provider);
            var mExact = !IsWildcard(ov.Model);
            var score = (pExact ? 2 : 0) + (mExact ? 1 : 0);
            if (score > bestScore)
            {
                bestScore = score;
                best = ov;
                if (bestScore == 3)
                    return best;
            }
        }
        return best;
    }

    private static bool IsWildcard(string? pattern) =>
        string.Equals((pattern ?? "").Trim(), "*", StringComparison.Ordinal);

    private static bool Matches(string pattern, string value)
    {
        var pat = (pattern ?? "").Trim();
        if (pat == "*") return true;
        return string.Equals(pat, value, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeModel(string model)
    {
        var slash = model.LastIndexOf('/');
        var name = slash >= 0 && slash + 1 < model.Length ? model[(slash + 1)..] : model;
        return name.Trim().ToLowerInvariant();
    }
}
