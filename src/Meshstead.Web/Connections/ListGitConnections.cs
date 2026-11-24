using Meshstead.Connections;
using Meshstead.Orgs;
using Meshstead.Tools.Git;
using Wolverine.Http;

namespace Meshstead.Web.Connections;

public static class ListGitConnectionsEndpoint
{
    /// <summary>
    /// One view per registered Git provider (the provider catalog's order), with the caller's connection of the kind where one
    /// exists (the caller is the caller middleware's, <c>[NotBody] Person caller</c>). Read only through
    /// <see cref="ConnectionStore"/>: no session is injected to read <see cref="Connection"/> or <see cref="SecretBlob"/>.
    /// </summary>
    public static async Task<IReadOnlyList<GitConnectionView>> LoadAsync([NotBody] Person caller, ConnectionStore connections, GitProviderCatalog git,
        CancellationToken ct)
    {
        var mine = await connections.ListAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), ct);
        return [.. git.All.Select(kind => GitConnectionView.Of(kind, mine.FirstOrDefault(c => c.Kind == kind.Id)))];
    }

    /// <summary>The caller's Git connections page: every registered Git provider's card, connected state where present. Never a secret.</summary>
    [WolverineGet("/api/me/git/connections")]
    public static IReadOnlyList<GitConnectionView> Get([NotBody] IReadOnlyList<GitConnectionView> views) => views;
}
