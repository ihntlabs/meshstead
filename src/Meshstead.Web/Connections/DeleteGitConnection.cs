using Meshstead.Connections;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Tools.Git;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Connections;

public static class DeleteGitConnectionEndpoint
{
    /// <summary>
    /// The caller's Git connection of <paramref name="id"/>, or the same fixed 404 for every record the route does not own:
    /// there is no such connection, it belongs to someone else, or its kind is not a registered Git provider (found through the
    /// store's id overload, which answers only the owner's own org's record; the caller is the caller middleware's).
    /// </summary>
    public static async Task<(ProblemDetails, Connection?)> LoadAsync(Guid id, [NotBody] Person caller, ConnectionStore connections, GitProviderCatalog git,
        CancellationToken ct)
    {
        var connection = await connections.FindAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), id, ct);
        if (connection is null || git.ForKind(connection.Kind) is null) return (Refusals.NotFound(), null);
        return (WolverineContinue.NoProblems, connection);
    }

    /// <summary>
    /// Removes the connection and its sealed blob in the endpoint's one commit, and revokes the id in that same commit: the
    /// credential a running command may hold is cut the moment the removal lands, and a commit that fails sends none. The answer
    /// is an empty 204: no provider body, no token, nothing the record held.
    /// </summary>
    [WolverineDelete("/api/me/git/connections/{id}"), EmptyResponse]
    public static (IMartenOp, OutgoingMessages) Delete([NotBody] Connection connection) =>
        (ConnectionStore.RemoveOp(connection), [new GitConnectionRevoked(connection.Id)]);
}
