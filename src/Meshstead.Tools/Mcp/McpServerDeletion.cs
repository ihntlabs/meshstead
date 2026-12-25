using Marten;
using Meshstead.Agents;
using Meshstead.Connections;
using Meshstead.Mcp;

namespace Meshstead.Tools.Mcp;

/// <summary>
/// Shared database staging for deleting an MCP server across HTTP and admin-tool paths.
/// </summary>
public static class McpServerDeletion
{
    /// <summary>
    /// Stages deletion of <paramref name="server"/>, its sealed secret blob, all per-person OAuth tokens for it,
    /// and strips all <c>mcp_{slug}_*</c> tools from every agent in the organization.
    /// Returns the number of agents updated.
    /// </summary>
    public static async Task<int> StageAsync(
        IDocumentSession session,
        McpOAuthTokenStore tokenStore,
        McpServer server,
        CancellationToken ct)
    {
        var org = new OrgId(server.OrgId);
        await tokenStore.StageDeleteForServerAsync(session, org, server.Id, ct);
        session.Delete(server);
        if (server.SecretBlobId is { } blobId)
            session.Delete<SecretBlob>(blobId);

        var prefix = $"mcp_{server.Slug}_";
        var agents = await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == server.OrgId)
            .ToListAsync(ct);

        var strippedAgents = 0;
        foreach (var agent in agents)
        {
            if (agent.Tools.Any(t => t.StartsWith(prefix, StringComparison.Ordinal)))
            {
                agent.Tools = [.. agent.Tools.Where(t => !t.StartsWith(prefix, StringComparison.Ordinal))];
                session.Store(agent);
                strippedAgents++;
            }
        }

        return strippedAgents;
    }
}
