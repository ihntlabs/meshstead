using Meshstead.Connections;
using Meshstead.Orgs;
using Wolverine.Http;

namespace Meshstead.Web.OAuth;

public static class GetMyOAuthAvailabilityEndpoint
{
    public static async Task<IReadOnlyDictionary<string, bool>> LoadAsync(
        [NotBody] Person caller,
        IOAuthAppCatalog catalog,
        IOAuthClientResolver resolver,
        CancellationToken ct)
    {
        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in catalog.All)
            result[app.Id] = await resolver.ResolveAsync(caller.OrgId, app.Id, ct) is not null;
        return result;
    }

    [WolverineGet("/api/me/oauth-clients")]
    public static IReadOnlyDictionary<string, bool> Get([NotBody] IReadOnlyDictionary<string, bool> availability) => availability;
}
