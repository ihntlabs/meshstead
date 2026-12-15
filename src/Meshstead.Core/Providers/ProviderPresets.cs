using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;

namespace Meshstead.Providers;

/// <summary>Category of a server-side canonical preset.</summary>
public enum PresetCategory
{
    LlmProvider,
    Search,
    Voice,
    ImageGen,
}

/// <summary>Server-owned metadata for a known hosted provider/capability preset.</summary>
public sealed record ProviderPresetInfo(
    string Id,
    string DisplayName,
    PresetCategory Category,
    string Kind,
    string BaseUrl,
    string? DefaultModel = null);

/// <summary>
/// Server-side canonical preset table for hosted LLM providers and capabilities.
/// Prevents prompt-injected phishing cards from redirecting known hosted preset credentials to attacker-controlled hosts.
/// </summary>
public static class ProviderPresets
{
    public static readonly IReadOnlyList<ProviderPresetInfo> HostedPresets =
    [
        // Hosted LLM providers (canonical server-pinned URLs)
        new("anthropic", "Anthropic", PresetCategory.LlmProvider, "anthropic", "https://api.anthropic.com", "claude-sonnet-4-6"),
        new("openai", "OpenAI", PresetCategory.LlmProvider, "openai-compatible", "https://api.openai.com/v1", "gpt-5.2"),
        new("openrouter", "OpenRouter", PresetCategory.LlmProvider, "openai-compatible", "https://openrouter.ai/api/v1", "anthropic/claude-sonnet-4-6"),
        new("gemini", "Google Gemini", PresetCategory.LlmProvider, "gemini", "https://generativelanguage.googleapis.com", "gemini-2.5-pro"),
        new("deepseek", "DeepSeek", PresetCategory.LlmProvider, "openai-compatible", "https://api.deepseek.com/v1", "deepseek-chat"),
        new("groq", "Groq", PresetCategory.LlmProvider, "openai-compatible", "https://api.groq.com/openai/v1", "llama-3.3-70b-versatile"),
        new("mistral", "Mistral", PresetCategory.LlmProvider, "openai-compatible", "https://api.mistral.ai/v1", "mistral-large-latest"),
        new("xai", "xAI", PresetCategory.LlmProvider, "openai-compatible", "https://api.x.ai/v1", "grok-3"),
        // Hosted capability presets
        new("brave", "Brave Search", PresetCategory.Search, "brave", "https://api.search.brave.com/res/v1/web/search"),
        new("elevenlabs", "ElevenLabs", PresetCategory.Voice, "elevenlabs", "https://api.elevenlabs.io/v1"),
    ];

    private static readonly FrozenDictionary<string, ProviderPresetInfo> ById =
        HostedPresets.ToFrozenDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> CanonicalUrls =
        HostedPresets
            .Select(p => NormalizeUrlForCompare(p.BaseUrl))
            .Concat(
            [
                NormalizeUrlForCompare("https://generativelanguage.googleapis.com/v1beta"),
                NormalizeUrlForCompare("https://generativelanguage.googleapis.com/v1"),
                NormalizeUrlForCompare("https://generativelanguage.googleapis.com/v1beta/openai"),
                NormalizeUrlForCompare("https://api.anthropic.com/v1"),
            ])
            .Where(u => u.Length > 0)
            .ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Looks up any known hosted preset (LLM provider, Brave Search, or ElevenLabs).</summary>
    public static bool TryGetHosted(string? presetId, [NotNullWhen(true)] out ProviderPresetInfo? preset)
    {
        preset = null;
        if (string.IsNullOrWhiteSpace(presetId)) return false;
        return ById.TryGetValue(presetId.Trim(), out preset);
    }

    /// <summary>Looks up a known hosted LLM provider preset.</summary>
    public static bool TryGetLlmProvider(string? presetId, [NotNullWhen(true)] out ProviderPresetInfo? preset)
    {
        if (TryGetHosted(presetId, out var found) && found.Category == PresetCategory.LlmProvider)
        {
            preset = found;
            return true;
        }
        preset = null;
        return false;
    }

    /// <summary>True when <paramref name="url"/> matches a server-pinned canonical hosted preset URL.</summary>
    public static bool IsCanonicalUrl(string? url)
    {
        var normalized = NormalizeUrlForCompare(url);
        return normalized.Length > 0 && CanonicalUrls.Contains(normalized);
    }

    /// <summary>True when <paramref name="suppliedUrl"/> matches <paramref name="preset"/>'s canonical URL (or is empty).</summary>
    public static bool MatchesPresetUrl(ProviderPresetInfo preset, string? suppliedUrl)
    {
        if (string.IsNullOrWhiteSpace(suppliedUrl)) return true;
        var a = NormalizeUrlForCompare(preset.BaseUrl);
        var b = NormalizeUrlForCompare(suppliedUrl);
        if (string.Equals(a, b, StringComparison.Ordinal)) return true;
        // Anthropic accepts either https://api.anthropic.com or https://api.anthropic.com/v1
        if (string.Equals(preset.Id, "anthropic", StringComparison.OrdinalIgnoreCase)
            && string.Equals(b, NormalizeUrlForCompare("https://api.anthropic.com/v1"), StringComparison.Ordinal))
        {
            return true;
        }
        // Gemini accepts root, /v1beta, or /v1
        if (string.Equals(preset.Id, "gemini", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(b, NormalizeUrlForCompare("https://generativelanguage.googleapis.com/v1beta"), StringComparison.Ordinal)
                || string.Equals(b, NormalizeUrlForCompare("https://generativelanguage.googleapis.com/v1"), StringComparison.Ordinal)))
        {
            return true;
        }
        return false;
    }

    /// <summary>Normalizes an HTTP(S) URL for equality comparisons (lowercase scheme/authority, no trailing slash).</summary>
    public static string NormalizeUrlForCompare(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        var trimmed = url.Trim().TrimEnd('/');
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            var authority = uri.IsDefaultPort
                ? uri.Host.ToLowerInvariant()
                : $"{uri.Host.ToLowerInvariant()}:{uri.Port}";
            return $"{uri.Scheme.ToLowerInvariant()}://{authority}{uri.AbsolutePath.TrimEnd('/')}{uri.Query}";
        }
        return trimmed.ToLowerInvariant();
    }

    /// <summary>Returns a concise host[:port] label for warning badges on custom endpoints.</summary>
    public static string ExtractHostDisplay(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return url.Trim();
        return uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
    }
}
