using Marten;
using Meshstead.Agents;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Messages;

namespace Meshstead.Tools.Mcp;

public sealed record McpServerDeletionResult(
    int StrippedAgents,
    IReadOnlyList<RevokeUpstreamOAuthGrant> RevocationMessages);

/// <summary>
/// Shared database staging for deleting an MCP server (or invalidating its per-user OAuth tokens) across HTTP and admin-tool paths.
/// </summary>
public static class McpServerDeletion
{
    /// <summary>
    /// Stages upstream OAuth revocations (for servers advertising a revocation endpoint) and deletes all per-person
    /// <see cref="McpOAuthToken"/> records and blobs for <paramref name="server"/> BEFORE the server or its sealed
    /// client secret blob is overwritten or deleted.
    /// </summary>
    public static async Task<IReadOnlyList<RevokeUpstreamOAuthGrant>> StageTokenRevocationsAndDeleteAsync(
        IDocumentSession session,
        McpOAuthTokenStore tokenStore,
        McpServerStore serverStore,
        OAuthRevocationStore revocations,
        McpServer server,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var org = new OrgId(server.OrgId);
        var tokens = await tokenStore.ListForServerAsync(org, server.Id, ct);
        var revocationMessages = new List<RevokeUpstreamOAuthGrant>();

        if (tokens.Count > 0
            && server.AuthKind == McpAuthKind.OAuth
            && !string.IsNullOrWhiteSpace(server.OAuth?.RevocationEndpoint))
        {
            var prepared = await revocations.PrepareForMcpTokensAsync(
                tokens,
                new Dictionary<Guid, McpServer> { [server.Id] = server },
                tokenStore,
                serverStore,
                now,
                ct);
            foreach (var rev in prepared)
            {
                rev.Execute(session);
                revocationMessages.Add(rev.Message);
            }
        }

        foreach (var op in McpOAuthTokenStore.RemoveOps(tokens))
            op.Execute(session);

        return revocationMessages;
    }

    /// <summary>
    /// Stages upstream OAuth revocations (for servers advertising a revocation endpoint), deletion of
    /// <paramref name="server"/>, its sealed secret blob, all per-person OAuth tokens for it,
    /// and strips all <c>mcp_{slug}_*</c> tools from every agent in the organization.
    /// Returns the number of agents updated and any durable revocation messages to cascade.
    /// </summary>
    public static async Task<McpServerDeletionResult> StageAsync(
        IDocumentSession session,
        McpOAuthTokenStore tokenStore,
        McpServerStore serverStore,
        OAuthRevocationStore revocations,
        McpServer server,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var revocationMessages = await StageTokenRevocationsAndDeleteAsync(
            session, tokenStore, serverStore, revocations, server, now, ct);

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

        return new McpServerDeletionResult(strippedAgents, revocationMessages);
    }
}
