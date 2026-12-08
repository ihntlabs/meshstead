using Marten;
using Meshstead.Gifs;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record GifAdminView(bool Enabled, bool HasKey, string? KeyLast4);

public static class AdminGifsEndpoint
{
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/gifs")]
    public static async Task<GifAdminView> Get([NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var setting = await session.LoadAsync<GifSetting>(caller.OrgId, ct);
        return setting is null
            ? new GifAdminView(false, false, null)
            : new GifAdminView(setting.Enabled, setting.HasKey, setting.KeyLast4);
    }
}
