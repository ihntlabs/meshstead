using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Tools.Mcp;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.OAuth;

public sealed record DisconnectMyMcpOAuthPlan(
    McpOAuthToken? Token,
    PreparedOAuthRevocation? Revocation);

public static class DisconnectMyMcpOAuthEndpoint
{
    public static async Task<(ProblemDetails, DisconnectMyMcpOAuthPlan?)> LoadAsync(
        string slug,
        [NotBody] Person caller,
        McpServerStore serverStore,
        McpOAuthTokenStore tokenStore,
        OAuthRevocationStore revocations,
        TimeProvider clock,
        CancellationToken ct)
    {
        var org = new OrgId(caller.OrgId);
        var server = await serverStore.FindBySlugAsync(org, slug, ct);
        if (server is null)
            return (Refusals.NotFound(), null);

        var token = await tokenStore.FindAsync(org, new PersonId(caller.Id), server.Id, ct);
        PreparedOAuthRevocation? revocation = null;
        if (token is not null)
        {
            revocation = await revocations.PrepareForMcpTokenAsync(
                token, server, tokenStore, serverStore, clock.GetUtcNow(), ct);
        }

        return (WolverineContinue.NoProblems, new DisconnectMyMcpOAuthPlan(token, revocation));
    }

    [WolverineDelete("/api/me/mcp/oauth/{slug}"), EmptyResponse]
    public static (IEnumerable<IMartenOp>, OutgoingMessages) Delete([NotBody] DisconnectMyMcpOAuthPlan plan)
    {
        var ops = new List<IMartenOp>();
        if (plan.Token is not null)
            ops.AddRange(McpOAuthTokenStore.RemoveOps([plan.Token]));

        var cascade = new OutgoingMessages();
        if (plan.Revocation is not null)
        {
            ops.Add(plan.Revocation.ToOp());
            cascade.Add(plan.Revocation.Message);
        }

        return (ops, cascade);
    }
}
