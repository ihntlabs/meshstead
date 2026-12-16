using Marten;
using Meshstead.Connections;
using Meshstead.Orgs;
using Wolverine.Http;

namespace Meshstead.Web.OAuth;

public static class GetMyOAuthAvailabilityEndpoint
{
    public static async Task<IReadOnlyDictionary<string, bool>> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        IOAuthAppCatalog catalog,
        IOAuthClientResolver resolver,
        CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in catalog.All)
        {
            if (org is not null && !org.IsPluginEnabled(app.PluginId))
            {
                result[app.Id] = false;
                continue;
            }
            result[app.Id] = await resolver.ResolveAsync(caller.OrgId, app.Id, ct) is not null;
        }
        return result;
    }

    [WolverineGet("/api/me/oauth-clients")]
    public static IReadOnlyDictionary<string, bool> Get([NotBody] IReadOnlyDictionary<string, bool> availability) => availability;
}
