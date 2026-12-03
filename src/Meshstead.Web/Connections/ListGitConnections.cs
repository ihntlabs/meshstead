using Marten;
using Meshstead.Connections;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Tools.Git;
using Wolverine.Http;

namespace Meshstead.Web.Connections;

public static class ListGitConnectionsEndpoint
{
    /// <summary>
    /// One view per registered Git provider whose plugin is enabled for the org, with the caller's connection of the kind where one
    /// exists (the caller is the caller middleware's, <c>[NotBody] Person caller</c>). Read only through
    /// <see cref="ConnectionStore"/>: no session is injected to read <see cref="Connection"/> or <see cref="SecretBlob"/>.
    /// </summary>
    public static async Task<IReadOnlyList<GitConnectionView>> LoadAsync([NotBody] Person caller, ConnectionStore connections,
        IQuerySession session, GitProviderCatalog git, IPluginCatalog plugins, CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        var mine = await connections.ListAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), ct);
        return
        [
            .. git.All
                .Where(kind => org is null || org.IsPluginEnabled(plugins.PluginOfConnectionKind(kind.Id)))
                .Select(kind => GitConnectionView.Of(kind, mine.FirstOrDefault(c => c.Kind == kind.Id))),
        ];
    }

    /// <summary>The caller's Git connections page: every registered Git provider's card, connected state where present. Never a secret.</summary>
    [WolverineGet("/api/me/git/connections")]
    public static IReadOnlyList<GitConnectionView> Get([NotBody] IReadOnlyList<GitConnectionView> views) => views;
}
