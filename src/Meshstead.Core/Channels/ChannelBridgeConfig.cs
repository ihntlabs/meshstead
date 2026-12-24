using System.Text.RegularExpressions;
using Marten.Schema;

namespace Meshstead.Channels;

/// <summary>Supported preset templates for out-of-process <c>bridge-v1</c> messaging channel bridges.</summary>
public static class ChannelBridgePresets
{
    public const string Matrix = "matrix";
    public const string Signal = "signal";
    public const string WhatsApp = "whatsapp";
    public const string Teams = "teams";
    public const string Custom = "custom";

    public static IReadOnlyList<string> All { get; } = [Matrix, Signal, WhatsApp, Teams, Custom];

    public static bool IsValid(string? preset) =>
        preset is not null && All.Contains(preset.Trim().ToLowerInvariant(), StringComparer.Ordinal);

    public static string Normalize(string? preset) =>
        string.IsNullOrWhiteSpace(preset) ? Custom : preset.Trim().ToLowerInvariant();

    /// <summary>Default capability profile applied when a preset is selected without explicit overrides.</summary>
    public static ChannelBridgeCapabilities DefaultCapabilities(string preset) =>
        Normalize(preset) switch
        {
            Matrix => new(SupportsEdits: true, SupportsButtons: false, SupportsThreads: true, SupportsTyping: true, SupportsFiles: true),
            Signal => new(SupportsEdits: false, SupportsButtons: false, SupportsThreads: false, SupportsTyping: true, SupportsFiles: true),
            WhatsApp => new(SupportsEdits: false, SupportsButtons: true, SupportsThreads: false, SupportsTyping: false, SupportsFiles: true),
            Teams => new(SupportsEdits: true, SupportsButtons: true, SupportsThreads: true, SupportsTyping: true, SupportsFiles: true),
            _ => new(SupportsEdits: true, SupportsButtons: true, SupportsThreads: true, SupportsTyping: true, SupportsFiles: false),
        };
}

/// <summary>Capability flags advertised by a configured out-of-process channel bridge.</summary>
public sealed record ChannelBridgeCapabilities(
    bool SupportsEdits,
    bool SupportsButtons,
    bool SupportsThreads,
    bool SupportsTyping,
    bool SupportsFiles);

/// <summary>Shared protocol constants and validation rules for out-of-process <c>bridge-v1</c> channel bridges.</summary>
public static partial class ChannelBridgeRules
{
    public const string ProtocolVersion = "bridge-v1";
    public const string ProtocolHeader = "X-Meshstead-Bridge-Protocol";
    public const string SignatureHeader = "X-Meshstead-Signature";
    public const string ChannelPrefix = "bridge:";
    public const int MaxBodyBytes = 262_144;
    public const int MaxSkewSeconds = 300;
    public const int MaxDisplayNameLength = 80;
    public const int MaxOutboundUrlLength = 2048;
    public const int MinSecretLength = 16;
    public const int MaxSecretLength = 512;

    public static bool IsValidSlug(string? slug) =>
        !string.IsNullOrEmpty(slug) && SlugRegex().IsMatch(slug);

    public static string NormalizeSlug(string? slug) =>
        (slug ?? "").Trim().ToLowerInvariant();

    public static string ChannelIdFor(string slug) => $"{ChannelPrefix}{slug}";

    public static bool IsBridgeChannelId(string? channelId) =>
        !string.IsNullOrEmpty(channelId)
        && channelId.StartsWith(ChannelPrefix, StringComparison.Ordinal)
        && IsValidSlug(channelId[ChannelPrefix.Length..]);

    public static bool TryParseChannelId(string? channelId, out string slug)
    {
        slug = "";
        if (string.IsNullOrEmpty(channelId) || !channelId.StartsWith(ChannelPrefix, StringComparison.Ordinal))
            return false;

        var candidate = channelId[ChannelPrefix.Length..];
        if (!IsValidSlug(candidate))
            return false;

        slug = candidate;
        return true;
    }

    public static string? ValidateOutboundUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return "Outbound URL is required.";

        var trimmed = url.Trim();
        if (trimmed.Length > MaxOutboundUrlLength)
            return $"Outbound URL must be {MaxOutboundUrlLength} characters or fewer.";

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return "Outbound URL must be a valid absolute http or https URL.";

        if (uri.Scheme is not ("http" or "https"))
            return "Outbound URL must use the http or https scheme.";

        if (string.IsNullOrWhiteSpace(uri.Host))
            return "Outbound URL must include a host name.";

        if (!string.IsNullOrEmpty(uri.UserInfo))
            return "Outbound URL must not embed credentials in the URL.";

        return null;
    }

    public static string InboundPathFor(string slug) => $"/api/channels/bridges/{slug}/inbound";

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex SlugRegex();
}

/// <summary>
/// Organization-scoped configuration for one out-of-process <c>bridge-v1</c> messaging channel bridge
/// (such as Matrix, Signal, WhatsApp, Teams, or a custom webhook adapter).
/// </summary>
public sealed class ChannelBridgeConfig
{
    public const string UniqueIndex = "mt_uidx_channel_bridge_org_slug";

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string Slug { get; set; } = "";
    public string ChannelId => ChannelBridgeRules.ChannelIdFor(Slug);
    public string DisplayName { get; set; } = "";
    public string Preset { get; set; } = ChannelBridgePresets.Custom;
    public string OutboundUrl { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool AllowPrivateNetwork { get; set; }

    public bool SupportsEdits { get; set; } = true;
    public bool SupportsButtons { get; set; } = true;
    public bool SupportsThreads { get; set; } = true;
    public bool SupportsTyping { get; set; } = true;
    public bool SupportsFiles { get; set; }

    public string? ProtectedSigningSecret { get; set; }
    public string? SigningSecretLast4 { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
    public Guid UpdatedBy { get; set; }

    [Version]
    public Guid Version { get; set; }

    /// <summary>Never exposes the protected signing secret in logs or diagnostics.</summary>
    public override string ToString() =>
        $"ChannelBridgeConfig {{ Slug = {Slug}, DisplayName = {DisplayName}, Preset = {Preset}, Enabled = {Enabled}, SigningSecret = [REDACTED] }}";
}
