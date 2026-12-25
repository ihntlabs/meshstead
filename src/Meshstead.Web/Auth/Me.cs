using Marten;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Web.Product;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public static class MeEndpoint
{
    /// <summary>
    /// The signed-in person, their org's name, and the org's enabled opt-in modules. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>, from the principal); the org is read here, as the other list reads do.
    /// </summary>
    [WolverineGet("/api/me")]
    public static async Task<MeResponse> Get([NotBody] Person caller, IQuerySession session, IPluginCatalog plugins, CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        IReadOnlyList<string> enabledPlugins =
        [
            .. plugins.All
                .Where(p => org?.IsPluginEnabled(p.Id) ?? p.DefaultEnabled)
                .Select(p => p.Id),
        ];
        return new MeResponse(caller.Id, caller.DisplayName, caller.Role, org?.Name ?? "", enabledPlugins, AppVersion.Current);
    }
}
