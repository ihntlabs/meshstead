using Meshstead.Connections;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Tools.Git;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Connections;

public sealed record DeleteConnectionPlan(Connection Connection, PreparedOAuthRevocation? Revocation);

public static class DeleteGitConnectionEndpoint
{
    /// <summary>
    /// The caller's Git connection of <paramref name="id"/>, or the same fixed 404 for every record the route does not own:
    /// there is no such connection, it belongs to someone else, or its kind is not a registered Git provider (found through the
    /// store's id overload, which answers only the owner's own org's record; the caller is the caller middleware's).
    /// </summary>
    public static async Task<(ProblemDetails, DeleteConnectionPlan?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        ConnectionStore connections,
        GitProviderCatalog git,
        IEnumerable<IConnectionKind> kinds,
        IOAuthClientResolver oauthClients,
        OAuthRevocationStore revocations,
        TimeProvider clock,
        CancellationToken ct)
    {
        var connection = await connections.FindAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), id, ct);
        if (connection is null || git.ForKind(connection.Kind) is null)
            return (Refusals.NotFound(), null);

        var revocation = await revocations.PrepareForConnectionAsync(
            connection, connections, kinds, oauthClients, clock.GetUtcNow(), ct);
        return (WolverineContinue.NoProblems, new DeleteConnectionPlan(connection, revocation));
    }

    /// <summary>
    /// Removes the connection and its sealed blob in the endpoint's one commit, revokes the local id, and stages
    /// durable upstream OAuth grant revocation when applicable. The answer is an empty 204.
    /// </summary>
    [WolverineDelete("/api/me/git/connections/{id}"), EmptyResponse]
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
