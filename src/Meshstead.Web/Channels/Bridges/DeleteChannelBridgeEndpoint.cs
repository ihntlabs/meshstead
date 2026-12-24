using Marten;
using Meshstead.Channels;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Channels.Bridges;

public static class DeleteChannelBridgeEndpoint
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
    [WolverineDelete("/api/admin/channels/bridges/{slug}"), EmptyResponse]
    public static IStorageAction<ChannelBridgeConfig> Delete(
        string slug,
        [NotBody] ChannelBridgeConfig existing,
        ChannelDirectory channels)
    {
        channels.RemoveBridge(existing.ChannelId);
        return Storage.Delete(existing);
    }
}
