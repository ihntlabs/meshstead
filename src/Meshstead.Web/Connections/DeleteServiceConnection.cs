using Meshstead.Connections;
using Meshstead.Messages;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Connections;

public static class DeleteServiceConnectionEndpoint
{
    /// <summary>
    /// Loads the caller's own non-Git service connection of <paramref name="id"/>, or answers the same fixed 404 for missing,
    /// other-person, or Git-provider records.
    /// </summary>
    public static async Task<(ProblemDetails, Connection?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        ConnectionStore connections,
        IEnumerable<IConnectionKind> kinds,
        CancellationToken ct)
    {
        var connection = await connections.FindAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), id, ct);
        if (connection is null || !kinds.Any(k => k is not IGitConnectionKind && k.Id == connection.Kind))
            return (Refusals.NotFound(), null);
        return (WolverineContinue.NoProblems, connection);
    }

    /// <summary>Removes the service connection and its sealed blob in one commit, invalidating any cached token.</summary>
    [WolverineDelete("/api/me/connections/{id}"), EmptyResponse]
    public static (IMartenOp, OutgoingMessages) Delete([NotBody] Connection connection) =>
        (ConnectionStore.RemoveOp(connection), [new GitConnectionRevoked(connection.Id)]);
}
