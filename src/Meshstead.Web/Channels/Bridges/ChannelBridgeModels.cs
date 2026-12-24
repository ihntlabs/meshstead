using Meshstead.Channels;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Channels.Bridges;

public sealed record ChannelBridgeView(
    Guid Id,
    string Slug,
    string ChannelId,
    string DisplayName,
    string Preset,
    string OutboundUrl,
    bool Enabled,
    bool AllowPrivateNetwork,
    bool SupportsEdits,
    bool SupportsButtons,
    bool SupportsThreads,
    bool SupportsTyping,
    bool SupportsFiles,
    bool SigningSecretSet,
    string? SigningSecretLast4,
    string InboundWebhookPath,
    string InboundWebhookUrl,
    string Protocol,
    int LinkedCount,
    DateTimeOffset UpdatedAt)
{
    public static ChannelBridgeView Of(ChannelBridgeConfig cfg, PublicUrl publicUrl, int linkedCount = 0)
    {
        var inboundPath = ChannelBridgeRules.InboundPathFor(cfg.Slug);
        var inboundUrl = $"{publicUrl.Value.ToString().TrimEnd('/')}{inboundPath}";
        return new ChannelBridgeView(
            cfg.Id,
            cfg.Slug,
            cfg.ChannelId,
            cfg.DisplayName,
            cfg.Preset,
            cfg.OutboundUrl,
            cfg.Enabled,
            cfg.AllowPrivateNetwork,
            cfg.SupportsEdits,
            cfg.SupportsButtons,
            cfg.SupportsThreads,
            cfg.SupportsTyping,
            cfg.SupportsFiles,
            !string.IsNullOrEmpty(cfg.ProtectedSigningSecret),
            cfg.SigningSecretLast4,
            inboundPath,
            inboundUrl,
            ChannelBridgeRules.ProtocolVersion,
            linkedCount,
            cfg.UpdatedAt);
    }
}

public sealed record ChannelBridgeCreatedView(ChannelBridgeView Bridge, string SigningSecret);

public sealed record ChannelBridgeTestResult(
    bool Ok,
    int? StatusCode,
    long LatencyMs,
    string? Error = null,
    string Protocol = ChannelBridgeRules.ProtocolVersion);

public sealed record BridgeInboundResponse(
    bool Accepted,
    string Kind,
    string ChannelId,
    string Protocol = ChannelBridgeRules.ProtocolVersion);

public sealed record CreateChannelBridgeRequest(
    string Slug,
    string DisplayName,
    string? Preset,
    string OutboundUrl,
    bool Enabled = true,
    bool AllowPrivateNetwork = false,
    bool? SupportsEdits = null,
    bool? SupportsButtons = null,
    bool? SupportsThreads = null,
    bool? SupportsTyping = null,
    bool? SupportsFiles = null,
    string? SigningSecret = null);

public sealed record UpdateChannelBridgeRequest(
    string DisplayName,
    string? Preset,
    string OutboundUrl,
    bool Enabled,
    bool AllowPrivateNetwork,
    bool SupportsEdits,
    bool SupportsButtons,
    bool SupportsThreads,
    bool SupportsTyping,
    bool SupportsFiles,
    string? SigningSecret = null);

internal static class ChannelBridgeValidation
{
    public static ProblemDetails ValidateCommonFields(
        string? displayName,
        string? preset,
        string? outboundUrl,
        string? signingSecret)
    {
        if (string.IsNullOrWhiteSpace(displayName) || displayName.Trim().Length > ChannelBridgeRules.MaxDisplayNameLength)
            return Refusals.BadRequest($"Display name must be between 1 and {ChannelBridgeRules.MaxDisplayNameLength} characters.");

        if (!string.IsNullOrWhiteSpace(preset) && !ChannelBridgePresets.IsValid(preset))
            return Refusals.BadRequest($"Unknown preset. Expected one of: {string.Join(", ", ChannelBridgePresets.All)}.");

        if (ChannelBridgeRules.ValidateOutboundUrl(outboundUrl) is { } urlError)
            return Refusals.BadRequest(urlError);

        if (!string.IsNullOrWhiteSpace(signingSecret))
        {
            var len = signingSecret.Trim().Length;
            if (len < ChannelBridgeRules.MinSecretLength || len > ChannelBridgeRules.MaxSecretLength)
                return Refusals.BadRequest($"Signing secret must be between {ChannelBridgeRules.MinSecretLength} and {ChannelBridgeRules.MaxSecretLength} characters.");
        }

        return WolverineContinue.NoProblems;
    }
}
