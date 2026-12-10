using Marten;
using Meshstead.Connections;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Wolverine.Http;

namespace Meshstead.Web.Connections;

public static class ListServiceConnectionsEndpoint
{
    /// <summary>
    /// One view per registered non-Git service connection kind (preserving registration order) whose plugin is enabled for the org,
    /// with the caller's connected state where one exists. Reads only through <see cref="ConnectionStore"/>; never returns a secret.
    /// </summary>
    public static async Task<IReadOnlyList<ServiceConnectionView>> LoadAsync(
        [NotBody] Person caller,
        ConnectionStore connections,
        IQuerySession session,
        IEnumerable<IConnectionKind> kinds,
        IPluginCatalog plugins,
        IOAuthClientResolver oauthClients,
        CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        var mine = await connections.ListAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), ct);
        var views = new List<ServiceConnectionView>();
        foreach (var kind in kinds)
        {
            if (kind is IGitConnectionKind) continue;
            if (org is not null && !org.IsPluginEnabled(plugins.PluginOfConnectionKind(kind.Id))) continue;
            var oauth = await ConnectionOAuthViewBuilder.BuildAsync(kind, caller.OrgId, oauthClients, ct);
            views.Add(ServiceConnectionView.Of(kind, mine.FirstOrDefault(c => c.Kind == kind.Id), oauth));
        }
        return views;
    }

    /// <summary>The caller's non-Git service connections page: one card per registered service kind, connected state where present.</summary>
    [WolverineGet("/api/me/connections")]
    public static IReadOnlyList<ServiceConnectionView> Get([NotBody] IReadOnlyList<ServiceConnectionView> views) => views;
}
