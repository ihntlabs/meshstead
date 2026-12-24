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

public static class RotateChannelBridgeSecretEndpoint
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

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/channels/bridges/{slug}/rotate-secret")]
    public static (ChannelBridgeCreatedView, Update<ChannelBridgeConfig>) Post(
        string slug,
        [NotBody] ChannelBridgeConfig existing,
        [NotBody] Person caller,
        ISecretProtector protector,
        ChannelDirectory channels,
        PublicUrl publicUrl,
        TimeProvider clock)
    {
        var secret = ChannelBridgeSignature.GenerateSecret();
        var now = clock.GetUtcNow();

        existing.ProtectedSigningSecret = protector.Protect(secret);
        existing.SigningSecretLast4 = ChannelBridgeSignature.Last4(secret);
        existing.UpdatedAt = now;
        existing.UpdatedBy = caller.Id;

        channels.UpsertBridge(existing);

        var view = new ChannelBridgeCreatedView(ChannelBridgeView.Of(existing, publicUrl), secret);
        return (view, Storage.Update(existing));
    }
}
