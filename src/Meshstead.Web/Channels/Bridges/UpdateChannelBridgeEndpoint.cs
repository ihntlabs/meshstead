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

public static class UpdateChannelBridgeEndpoint
{
    public static async Task<(ProblemDetails, ChannelBridgeConfig?)> LoadAsync(
        string slug,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var normalized = ChannelBridgeRules.NormalizeSlug(slug);
        if (!ChannelBridgeRules.IsValidSlug(normalized))
            return (Refusals.NotFound(), null);

        var existing = await session.Query<ChannelBridgeConfig>()
            .FirstOrDefaultAsync(b => b.OrgId == caller.OrgId && b.Slug == normalized, ct);
        return existing is null
            ? (Refusals.NotFound(), null)
            : (WolverineContinue.NoProblems, existing);
    }

    public static ProblemDetails Validate(UpdateChannelBridgeRequest? req) =>
        req is null
            ? Refusals.BadRequest("Request body is required.")
            : ChannelBridgeValidation.ValidateCommonFields(req.DisplayName, req.Preset, req.OutboundUrl, req.SigningSecret);

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/channels/bridges/{slug}")]
    public static (ChannelBridgeView, Update<ChannelBridgeConfig>) Put(
        string slug,
        UpdateChannelBridgeRequest req,
        [NotBody] ChannelBridgeConfig existing,
        [NotBody] Person caller,
        ISecretProtector protector,
        ChannelDirectory channels,
        PublicUrl publicUrl,
        TimeProvider clock)
    {
        existing.DisplayName = req.DisplayName.Trim();
        if (!string.IsNullOrWhiteSpace(req.Preset))
            existing.Preset = ChannelBridgePresets.Normalize(req.Preset);
        existing.OutboundUrl = req.OutboundUrl.Trim();
        existing.Enabled = req.Enabled;
        existing.AllowPrivateNetwork = req.AllowPrivateNetwork;
        existing.SupportsEdits = req.SupportsEdits;
        existing.SupportsButtons = req.SupportsButtons;
        existing.SupportsThreads = req.SupportsThreads;
        existing.SupportsTyping = req.SupportsTyping;
        existing.SupportsFiles = req.SupportsFiles;

        if (!string.IsNullOrWhiteSpace(req.SigningSecret))
        {
            var rawSecret = req.SigningSecret.Trim();
            existing.ProtectedSigningSecret = protector.Protect(rawSecret);
            existing.SigningSecretLast4 = ChannelBridgeSignature.Last4(rawSecret);
        }

        existing.UpdatedAt = clock.GetUtcNow();
        existing.UpdatedBy = caller.Id;

        channels.UpsertBridge(existing);
        return (ChannelBridgeView.Of(existing, publicUrl), Storage.Update(existing));
    }
}
