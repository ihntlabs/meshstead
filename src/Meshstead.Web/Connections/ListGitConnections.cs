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
        IQuerySession session, GitProviderCatalog git, IPluginCatalog plugins, IOAuthClientResolver oauthClients, CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        var mine = await connections.ListAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), ct);
        var views = new List<GitConnectionView>();
        foreach (var kind in git.All)
        {
            if (org is not null && !org.IsPluginEnabled(plugins.PluginOfConnectionKind(kind.Id)))
                continue;
            var oauth = await ConnectionOAuthViewBuilder.BuildAsync(kind, caller.OrgId, oauthClients, ct);
            views.Add(GitConnectionView.Of(kind, mine.FirstOrDefault(c => c.Kind == kind.Id), oauth));
        }
        return views;
    }

    /// <summary>The caller's Git connections page: every registered Git provider's card, connected state where present. Never a secret.</summary>
    [WolverineGet("/api/me/git/connections")]
    public static IReadOnlyList<GitConnectionView> Get([NotBody] IReadOnlyList<GitConnectionView> views) => views;
}

internal static class ConnectionOAuthViewBuilder
{
    public static async Task<ConnectionOAuthView?> BuildAsync(
        IConnectionKind kind,
        Guid orgId,
        IOAuthClientResolver resolver,
        CancellationToken ct)
    {
        if (kind is not IOAuthConnectionKind oauthKind)
            return null;

        var available = await resolver.ResolveAsync(orgId, oauthKind.OAuth.Id, ct) is not null;
        if (!available)
            return null;

        var scopes = oauthKind.OAuth.ScopeOptions?
            .Select(s => new OAuthScopeOptionView(s.Id, s.Label))
            .ToList() ?? [];
        return new ConnectionOAuthView(
            true,
            scopes,
            !string.IsNullOrWhiteSpace(oauthKind.OAuth.RevocationEndpoint),
            oauthKind.OAuth.ConnectedAppsUrl);
    }
}
