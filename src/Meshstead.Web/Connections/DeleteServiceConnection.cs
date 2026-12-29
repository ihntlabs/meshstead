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
    public static async Task<(ProblemDetails, DeleteConnectionPlan?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        ConnectionStore connections,
        IEnumerable<IConnectionKind> kinds,
        IOAuthClientResolver oauthClients,
        OAuthRevocationStore revocations,
        TimeProvider clock,
        CancellationToken ct)
    {
        var connection = await connections.FindAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), id, ct);
        if (connection is null || !kinds.Any(k => k is not IGitConnectionKind && k.Id == connection.Kind))
            return (Refusals.NotFound(), null);

        var revocation = await revocations.PrepareForConnectionAsync(
            connection, connections, kinds, oauthClients, clock.GetUtcNow(), ct);
        return (WolverineContinue.NoProblems, new DeleteConnectionPlan(connection, revocation));
    }

    /// <summary>Removes the service connection and its sealed blob in one commit, invalidating any cached token and staging upstream revocation when supported.</summary>
    [WolverineDelete("/api/me/connections/{id}"), EmptyResponse]
    public static (IEnumerable<IMartenOp>, OutgoingMessages) Delete([NotBody] DeleteConnectionPlan plan)
    {
        List<IMartenOp> ops = [ConnectionStore.RemoveOp(plan.Connection)];
        OutgoingMessages cascade = [new GitConnectionRevoked(plan.Connection.Id)];
        if (plan.Revocation is not null)
        {
            ops.Add(plan.Revocation.ToOp());
            cascade.Add(plan.Revocation.Message);
        }
        return (ops, cascade);
    }
}
