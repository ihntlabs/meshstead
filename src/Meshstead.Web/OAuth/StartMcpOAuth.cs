using Meshstead.Auth;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Tools.Mcp;
using Meshstead.Web.Connections;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.OAuth;

public sealed record StartMcpOAuthInput(string? ReturnUrl = null);

public static class StartMcpOAuthEndpoint
{
    public sealed record PreparedStart(
        OAuthConnectFlowState Flow,
        string AuthorizeUrl);

    public static async Task<(ProblemDetails, PreparedStart?)> LoadAsync(
        string slug,
        StartMcpOAuthInput? input,
        [NotBody] Person caller,
        McpServerStore store,
        SecretKey key,
        PublicUrl publicUrl,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (!key.Present)
            return (new ProblemDetails { Status = StatusCodes.Status503ServiceUnavailable, Title = GitConnectionProblems.NoKey }, null);

        var server = await store.FindBySlugAsync(new OrgId(caller.OrgId), slug, ct);
        if (server is null)
            return (Refusals.NotFound(), null);
        if (!server.Enabled || server.Transport != McpTransportKind.Http || server.AuthKind != McpAuthKind.OAuth)
            return (Refusals.BadRequest($"MCP server \"{server.Name}\" is not enabled for OAuth 2.1."), null);

        if (server.OAuth is not
            {
                AuthorizationEndpoint: { } authEndpointRaw,
                TokenEndpoint: { } tokenEndpointRaw,
                AuthorizationServerIssuer: { } issuer,
                ClientId: { } clientId,
            }
            || !McpRules.TryNormalizeUrl(authEndpointRaw, out var authUri, out _)
            || !McpRules.TryNormalizeUrl(tokenEndpointRaw, out _, out _)
            || !McpRules.TryNormalizeUrl(server.Url, out var mcpUri, out _))
        {
            return (Refusals.BadRequest($"MCP server \"{server.Name}\" OAuth 2.1 metadata or Client ID is incomplete. Ask an admin to edit and save it."), null);
        }

        var state = PkceHelper.GenerateToken();
        var corr = PkceHelper.GenerateToken();
        var verifier = PkceHelper.GenerateCodeVerifier();
        var challenge = PkceHelper.ComputeS256Challenge(verifier);
        var now = clock.GetUtcNow();
        var callbackUrl = new Uri(publicUrl.Value, McpOAuthCallbackEndpoint.CallbackPath).ToString();
        var resource = McpRules.CanonicalResourceUri(mcpUri);
        var returnUrl = OAuthHelpers.SafeReturnUrl(input?.ReturnUrl, "/settings/integrations?tab=connections");

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["flow_kind"] = "mcp_oauth",
            ["server_id"] = server.Id.ToString("D"),
            ["slug"] = server.Slug,
            ["issuer"] = issuer,
            ["token_endpoint"] = tokenEndpointRaw,
            ["client_id"] = clientId,
            ["redirect_uri"] = callbackUrl,
            ["resource"] = resource,
        };
        if (!string.IsNullOrWhiteSpace(server.OAuth.Scopes))
            metadata["scopes"] = server.OAuth.Scopes;

        var flow = new OAuthConnectFlowState
        {
            Id = state,
            OrgId = caller.OrgId,
            PersonId = caller.Id,
            ProviderId = $"mcp:{server.Slug}",
            CodeVerifier = verifier,
            CorrelationToken = corr,
            ReturnUrl = returnUrl,
            ExpiresAt = now + OAuthHelpers.FlowStateTtl,
            Metadata = metadata,
        };

        var qs = new List<string>
        {
            $"response_type=code",
            $"client_id={Uri.EscapeDataString(clientId)}",
            $"redirect_uri={Uri.EscapeDataString(callbackUrl)}",
            $"code_challenge={Uri.EscapeDataString(challenge)}",
            $"code_challenge_method=S256",
            $"state={Uri.EscapeDataString(state)}",
            $"resource={Uri.EscapeDataString(resource)}",
        };
        if (!string.IsNullOrWhiteSpace(server.OAuth.Scopes))
            qs.Add($"scope={Uri.EscapeDataString(server.OAuth.Scopes)}");

        var sep = authUri.Query.Length > 0 ? "&" : "?";
        var authorizeUrl = $"{authUri}{sep}{string.Join("&", qs)}";
        return (WolverineContinue.NoProblems, new PreparedStart(flow, authorizeUrl));
    }

    [WolverinePost("/api/oauth/mcp/{slug}/start")]
    public static (OAuthStartResponse, IStorageAction<OAuthConnectFlowState>) Post(
        StartMcpOAuthInput? input,
        [NotBody] PreparedStart prepared,
        HttpContext httpContext)
    {
        OAuthHelpers.SetCorrelationCookie(httpContext, prepared.Flow.CorrelationToken, prepared.Flow.ExpiresAt);
        return (new OAuthStartResponse(prepared.AuthorizeUrl), Storage.Insert(prepared.Flow));
    }
}
