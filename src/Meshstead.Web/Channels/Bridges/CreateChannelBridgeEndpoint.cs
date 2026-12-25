using Marten;
using Meshstead.Channels;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Channels.Bridges;

public static class CreateChannelBridgeEndpoint
{
    public static async Task<ProblemDetails> ValidateAsync(
        CreateChannelBridgeRequest? req,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        if (req is null)
            return Refusals.BadRequest("Request body is required.");

        var slug = ChannelBridgeRules.NormalizeSlug(req.Slug);
        if (!ChannelBridgeRules.IsValidSlug(slug))
            return Refusals.BadRequest("Slug must be 2–32 characters: lowercase letters, digits, and hyphens, starting with a letter or digit.");

        var common = ChannelBridgeValidation.ValidateCommonFields(req.DisplayName, req.Preset, req.OutboundUrl, req.SigningSecret);
        if (common != WolverineContinue.NoProblems)
            return common;

        var exists = await session.Query<ChannelBridgeConfig>()
            .AnyAsync(b => b.OrgId == caller.OrgId && b.Slug == slug, ct);
        if (exists)
            return Refusals.Conflict($"A channel bridge with slug '{slug}' already exists.");

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/channels/bridges")]
    public static (ChannelBridgeCreatedView, IStorageAction<ChannelBridgeConfig>) Post(
        CreateChannelBridgeRequest req,
        [NotBody] Person caller,
        ISecretProtector protector,
        ChannelDirectory channels,
        PublicUrl publicUrl,
        TimeProvider clock)
    {
        var slug = ChannelBridgeRules.NormalizeSlug(req.Slug);
        var preset = ChannelBridgePresets.Normalize(req.Preset);
        var defaults = ChannelBridgePresets.DefaultCapabilities(preset);
        var secret = string.IsNullOrWhiteSpace(req.SigningSecret)
            ? ChannelBridgeSignature.GenerateSecret()
            : req.SigningSecret.Trim();
        var now = clock.GetUtcNow();

        var config = new ChannelBridgeConfig
        {
            Id = ChannelIds.BridgeConfigId(caller.OrgId, slug),
            OrgId = caller.OrgId,
            Slug = slug,
            DisplayName = req.DisplayName.Trim(),
            Preset = preset,
            OutboundUrl = req.OutboundUrl.Trim(),
            Enabled = req.Enabled,
            AllowPrivateNetwork = req.AllowPrivateNetwork,
            SupportsEdits = req.SupportsEdits ?? defaults.SupportsEdits,
            SupportsButtons = req.SupportsButtons ?? defaults.SupportsButtons,
            SupportsThreads = req.SupportsThreads ?? defaults.SupportsThreads,
            SupportsTyping = req.SupportsTyping ?? defaults.SupportsTyping,
            SupportsFiles = req.SupportsFiles ?? defaults.SupportsFiles,
            ProtectedSigningSecret = protector.Protect(secret),
            SigningSecretLast4 = ChannelBridgeSignature.Last4(secret),
            UpdatedAt = now,
            UpdatedBy = caller.Id,
        };

        channels.UpsertBridge(config);

        var response = new ChannelBridgeCreatedView(ChannelBridgeView.Of(config, publicUrl), secret);
        return (response, Storage.Insert(config));
    }
}
