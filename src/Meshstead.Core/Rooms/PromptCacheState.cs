namespace Meshstead.Rooms;

/// <summary>Canonical prompt-cache tier names recorded on <see cref="TokenUsage"/> and <see cref="PromptCacheState"/>.</summary>
public static class PromptCacheTier
{
    public const string Interactive = "interactive";
    public const string Background = "background";
}

/// <summary>
/// <c>ChatOptions.AdditionalProperties</c> keys and Anthropic wire TTL values used to pass prompt-cache hints
/// from turn handlers to provider chat clients.
/// </summary>
public static class PromptCacheHints
{
    public const string TtlProperty = "meshstead:cache_ttl";
    public const string SystemTtlProperty = "meshstead:system_cache_ttl";
    public const string ExplicitBreakpointProperty = "meshstead:cache_breakpoint";
    public const int ShortTtlSeconds = 300;
    public const int ExtendedTtlSeconds = 3600;
    public const string ShortTtlWire = "5m";
    public const string ExtendedTtlWire = "1h";

    /// <summary>Maps a TTL in seconds to the Anthropic wire string (<c>"1h"</c> or <c>"5m"</c>).</summary>
    public static string ToWireTtl(int ttlSeconds) =>
        ttlSeconds >= ExtendedTtlSeconds ? ExtendedTtlWire : ShortTtlWire;
}

/// <summary>Configurable prompt-cache TTL policy (<c>Meshstead:PromptCache:*</c>).</summary>
public sealed class PromptCacheSettings
{
    public int InteractiveTtlSeconds { get; set; } = PromptCacheHints.ExtendedTtlSeconds;
    public int ShortInteractiveTtlSeconds { get; set; } = PromptCacheHints.ShortTtlSeconds;
    public int ExtendedTtlMinTokens { get; set; } = 8000;
    public int BackgroundTtlSeconds { get; set; } = PromptCacheHints.ShortTtlSeconds;
    public bool EnableExtendedAnthropicTtl { get; set; } = false;

    /// <summary>Returns a configuration problem description if any TTL or threshold is invalid, or <c>null</c> when valid.</summary>
    public string? Problem()
    {
        if (!IsValidTtl(InteractiveTtlSeconds))
            return $"Meshstead:PromptCache:InteractiveTtlSeconds is {InteractiveTtlSeconds}; it must be 300 or 3600.";
        if (!IsValidTtl(ShortInteractiveTtlSeconds))
            return $"Meshstead:PromptCache:ShortInteractiveTtlSeconds is {ShortInteractiveTtlSeconds}; it must be 300 or 3600.";
        if (!IsValidTtl(BackgroundTtlSeconds))
            return $"Meshstead:PromptCache:BackgroundTtlSeconds is {BackgroundTtlSeconds}; it must be 300 or 3600.";
        if (ExtendedTtlMinTokens < 0)
            return $"Meshstead:PromptCache:ExtendedTtlMinTokens is {ExtendedTtlMinTokens}; it must be non-negative.";
        return null;
    }

    private static bool IsValidTtl(int seconds) =>
        seconds is PromptCacheHints.ShortTtlSeconds or PromptCacheHints.ExtendedTtlSeconds;
}

/// <summary>Persisted warm prompt-cache state for an agent in a <see cref="ConversationThread"/>.</summary>
public sealed class PromptCacheState
{
    public string Agent { get; set; } = "";
    public string Tier { get; set; } = PromptCacheTier.Interactive;
    public int TtlSeconds { get; set; } = PromptCacheHints.ShortTtlSeconds;
    public DateTimeOffset WarmUntil { get; set; }
    public DateTimeOffset LastUpdatedAt { get; set; }
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public long? LastCacheCreationTokens { get; set; }
    public long? LastCacheReadTokens { get; set; }
    /// <summary>Reasoning effort used on the step that warmed this cache entry (null means thinking/reasoning was off/default).</summary>
    public Meshstead.Agents.ReasoningEffort? LastReasoningEffort { get; set; }
}

/// <summary>Resolved prompt-cache TTL decision for a single model call.</summary>
public sealed record PromptCacheDecision(
    string Tier,
    int MessageTtlSeconds,
    int SystemTtlSeconds,
    bool AllowExtendedAnthropicTtl)
{
    /// <summary>Longest TTL requested on this call (used when reporting the warm window if response breakdown is absent).</summary>
    public int EffectiveTtlSeconds => Math.Max(MessageTtlSeconds, SystemTtlSeconds);
}

/// <summary>Selects prompt-cache tier and TTLs from turn context, provider, and prompt size.</summary>
public static class PromptCachePolicy
{
    /// <summary>
    /// Resolves the prompt-cache tier and TTLs for a model call.
    /// Interactive threads at or above <see cref="PromptCacheSettings.ExtendedTtlMinTokens"/> on default
    /// <c>api.anthropic.com</c> get mixed TTLs (1h on system+tools, 5m on messages) when extended TTL is opted in
    /// via <see cref="PromptCacheSettings.EnableExtendedAnthropicTtl"/>;
    /// default settings, custom <c>baseUrl</c> proxies, background runs, one-shot calls, and smaller prompts use 5m everywhere.
    /// </summary>
    public static PromptCacheDecision Resolve(
        TurnContext ctx,
        string providerKind,
        int estimatedPromptTokens,
        PromptCacheSettings settings,
        bool isOneShot = false,
        string? baseUrl = null)
    {
        var interactive = !isOneShot && Initiators.IsInteractivePerson(ctx.InitiatedBy);
        var tier = interactive ? PromptCacheTier.Interactive : PromptCacheTier.Background;
        var isAnthropic = string.Equals(providerKind, "anthropic", StringComparison.OrdinalIgnoreCase);
        var allowExtended = settings.EnableExtendedAnthropicTtl && isAnthropic && IsDefaultAnthropicEndpoint(baseUrl);

        if (!allowExtended)
        {
            var fallback = Math.Min(
                interactive ? settings.ShortInteractiveTtlSeconds : settings.BackgroundTtlSeconds,
                PromptCacheHints.ShortTtlSeconds);
            return new PromptCacheDecision(tier, fallback, fallback, AllowExtendedAnthropicTtl: false);
        }

        if (!interactive)
        {
            var bgTtl = settings.BackgroundTtlSeconds;
            return new PromptCacheDecision(tier, bgTtl, bgTtl, AllowExtendedAnthropicTtl: true);
        }

        if (estimatedPromptTokens >= settings.ExtendedTtlMinTokens)
        {
            return new PromptCacheDecision(
                tier,
                MessageTtlSeconds: settings.ShortInteractiveTtlSeconds,
                SystemTtlSeconds: settings.InteractiveTtlSeconds,
                AllowExtendedAnthropicTtl: true);
        }

        return new PromptCacheDecision(
            tier,
            MessageTtlSeconds: settings.ShortInteractiveTtlSeconds,
            SystemTtlSeconds: settings.ShortInteractiveTtlSeconds,
            AllowExtendedAnthropicTtl: true);
    }

    /// <summary>True only when <paramref name="baseUrl"/> is empty or points to Anthropic's default <c>api.anthropic.com</c> host.</summary>
    public static bool IsDefaultAnthropicEndpoint(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return true;
        return Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri)
            && string.Equals(uri.Host, "api.anthropic.com", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Protects warm Anthropic prompt caches from mid-window reasoning effort / <c>thinking.budget_tokens</c> changes.</summary>
public static class WarmCacheEffortGuard
{
    /// <summary>
    /// Returns true when an active warm Anthropic prompt cache exists for the exact same provider and model,
    /// meaning auto-selected reasoning effort should be pinned to <paramref name="pinnedEffort"/> (which may be null)
    /// to avoid changing <c>thinking.budget_tokens</c> and invalidating the cached prefix.
    /// </summary>
    public static bool TryPin(
        string providerKind,
        string providerName,
        string model,
        PromptCacheState? warmState,
        DateTimeOffset now,
        out Meshstead.Agents.ReasoningEffort? pinnedEffort)
    {
        if (warmState is not null
            && string.Equals(providerKind, "anthropic", StringComparison.OrdinalIgnoreCase)
            && warmState.WarmUntil > now
            && string.Equals(warmState.Provider, providerName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(warmState.Model, model, StringComparison.Ordinal))
        {
            pinnedEffort = warmState.LastReasoningEffort;
            return true;
        }
        pinnedEffort = null;
        return false;
    }
}
