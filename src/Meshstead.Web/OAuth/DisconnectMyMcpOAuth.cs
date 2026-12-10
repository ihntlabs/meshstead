using Marten;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Tools.Mcp;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.OAuth;

public static class DisconnectMyMcpOAuthEndpoint
{
    public static async Task<(ProblemDetails, McpServer?)> LoadAsync(
        string slug,
        [NotBody] Person caller,
        McpServerStore store,
        CancellationToken ct)
    {
        var server = await store.FindBySlugAsync(new OrgId(caller.OrgId), slug, ct);
        return server is null ? (Refusals.NotFound(), null) : (WolverineContinue.NoProblems, server);
    }

    [WolverineDelete("/api/me/mcp/oauth/{slug}"), EmptyResponse]
    public static Task Delete(
        [NotBody] Person caller,
        [NotBody] McpServer server,
        IDocumentSession session,
        McpOAuthTokenStore tokenStore,
        CancellationToken ct) =>
        tokenStore.StageDeleteForPersonAsync(session, new OrgId(caller.OrgId), new PersonId(caller.Id), server.Id, ct);
}
