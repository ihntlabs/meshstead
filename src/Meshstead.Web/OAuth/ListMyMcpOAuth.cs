using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Tools.Mcp;
using Wolverine.Http;

namespace Meshstead.Web.OAuth;

public sealed record McpOAuthConnectionView(
    string Slug,
    string Name,
    string Url,
    bool Ready,
    bool Connected,
    DateTimeOffset? ConnectedAt,
    DateTimeOffset? AccessTokenExpiresAt,
    bool HasRefreshToken,
    string? GrantedScopes,
    bool NeedsReconnect,
    bool SupportsUpstreamRevocation = false);

public static class ListMyMcpOAuthEndpoint
{
    [WolverineGet("/api/me/mcp/oauth")]
    public static async Task<IReadOnlyList<McpOAuthConnectionView>> Get(
        [NotBody] Person caller,
        McpServerStore serverStore,
        McpOAuthTokenStore tokenStore,
        CancellationToken ct)
    {
        var org = new OrgId(caller.OrgId);
        var person = new PersonId(caller.Id);
        var servers = (await serverStore.ListAsync(org, ct))
            .Where(s => s.Enabled && s.Transport == McpTransportKind.Http && s.AuthKind == McpAuthKind.OAuth)
            .ToList();
        if (servers.Count == 0) return [];

        var byServer = (await tokenStore.ListForPersonAsync(org, person, ct))
            .ToDictionary(t => t.ServerId);

        return servers.Select(s =>
        {
            var ready = s.OAuth is { AuthorizationEndpoint: not null, TokenEndpoint: not null, ClientId: not null };
            byServer.TryGetValue(s.Id, out var token);
            return new McpOAuthConnectionView(
                s.Slug,
                s.Name,
                s.Url,
                ready,
                token is not null,
                token?.ConnectedAt,
                token?.AccessTokenExpiresAt,
                token?.HasRefreshToken ?? false,
                token?.GrantedScopes,
                token?.NeedsReconnect ?? false,
                !string.IsNullOrWhiteSpace(s.OAuth?.RevocationEndpoint));
        }).ToList();
    }
}
