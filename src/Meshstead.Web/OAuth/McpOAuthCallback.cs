using Marten;
using Meshstead.Connections;
using Meshstead.Identity;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.OAuth;

public sealed record McpOAuthLoaded(
    OAuthConnectFlowState? Flow,
    Person? Caller,
    McpServer? Server);

public static class McpOAuthCallbackEndpoint
{
    public const string CallbackPath = "/api/oauth/mcp/callback";
    private const string DefaultReturn = "/settings/integrations?tab=connections";

    public static async Task<McpOAuthLoaded> LoadAsync(
        string? state,
        IQuerySession session,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(state))
            return new McpOAuthLoaded(null, null, null);

        var flow = await session.LoadAsync<OAuthConnectFlowState>(state, ct);
        if (flow is null)
            return new McpOAuthLoaded(null, null, null);

        var serverId = flow.Metadata.TryGetValue("server_id", out var sid) && Guid.TryParse(sid, out var parsed)
            ? parsed
            : Guid.Empty;

        var batch = session.CreateBatchQuery();
        var callerRead = batch.Load<Person>(flow.PersonId);
        var serverRead = serverId != Guid.Empty ? batch.Load<McpServer>(serverId) : null;
        await batch.Execute(ct);
        return new McpOAuthLoaded(flow, await callerRead, serverRead is not null ? await serverRead : null);
    }

    public static IResult Validate(
        string? code,
        string? error,
        string? iss,
        [NotBody] McpOAuthLoaded loaded,
        HttpContext httpContext,
        TimeProvider clock)
    {
        var flow = loaded.Flow;
        var returnBase = flow?.ReturnUrl ?? DefaultReturn;

        if (!string.IsNullOrWhiteSpace(error))
        {
            OAuthHelpers.VerifyAndClearCorrelationCookie(httpContext, flow?.CorrelationToken ?? "");
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "provider_error"));
        }

        if (flow is null
            || !flow.Metadata.TryGetValue("flow_kind", out var kind)
            || !string.Equals(kind, "mcp_oauth", StringComparison.Ordinal)
            || !flow.ProviderId.StartsWith("mcp:", StringComparison.Ordinal)
            || flow.ExpiresAt <= clock.GetUtcNow())
        {
            OAuthHelpers.VerifyAndClearCorrelationCookie(httpContext, "");
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "invalid_state"));
        }

        if (!OAuthHelpers.VerifyAndClearCorrelationCookie(httpContext, flow.CorrelationToken))
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "invalid_state"));

        var signedInPerson = httpContext.User.GetPersonId();
        if (signedInPerson is null || signedInPerson.Value.Value != flow.PersonId)
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "session_mismatch"));

        var caller = loaded.Caller;
        if (caller is null || caller.DisabledAt is not null || caller.OrgId != flow.OrgId)
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "account_disabled"));

        var server = loaded.Server;
        if (server is null || server.OrgId != flow.OrgId || !server.Enabled || server.AuthKind != McpAuthKind.OAuth)
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "not_configured"));

        // RFC 9207: when Authorization Server returns 'iss', verify it strictly matches pinned issuer.
        if (!string.IsNullOrWhiteSpace(iss)
            && (!flow.Metadata.TryGetValue("issuer", out var expectedIss)
                || !string.Equals(iss, expectedIss, StringComparison.Ordinal)))
        {
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "issuer_mismatch"));
        }

        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(flow.CodeVerifier))
            return Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", "invalid_state"));

        return WolverineContinue.Result();
    }

    // Idiom deviation: OAuth GET callback atomically consumes ephemeral flow state before exchanging the authorization code
    // so a concurrent or failed callback cannot replay the state or code, matching ConnectionOAuthCallbackEndpoint.
    [AllowAnonymous]
    [WolverineGet(CallbackPath)]
    public static async Task<(IResult, IEnumerable<IMartenOp>)> Get(
        string? code,
        [NotBody] McpOAuthLoaded loaded,
        IDocumentStore store,
        IMcpOAuthClient oauthClient,
        McpServerStore serverStore,
        McpOAuthTokenStore tokenStore,
        InternalDestinations destinations,
        SecretKey key,
        TimeProvider clock,
        CancellationToken ct)
    {
        var flow = loaded.Flow!;
        var server = loaded.Server!;
        var now = clock.GetUtcNow();
        var emptyOps = Array.Empty<IMartenOp>();
        var returnBase = flow.ReturnUrl;

        IResult ErrorRedirect(string codeName) =>
            Results.Redirect(OAuthHelpers.AppendQuery(returnBase, "oauth_error", codeName));

        if (!await OAuthHelpers.ConsumeFlowStateAsync(store, flow.Id, now, ct))
            return (ErrorRedirect("invalid_state"), emptyOps);

        if (!key.Present)
            return (ErrorRedirect("no_key"), emptyOps);

        if (!flow.Metadata.TryGetValue("token_endpoint", out var tokenUrlRaw)
            || !Uri.TryCreate(tokenUrlRaw, UriKind.Absolute, out var tokenEndpoint)
            || !flow.Metadata.TryGetValue("client_id", out var clientId)
            || !flow.Metadata.TryGetValue("redirect_uri", out var redirectRaw)
            || !Uri.TryCreate(redirectRaw, UriKind.Absolute, out var redirectUri)
            || !flow.Metadata.TryGetValue("resource", out var resource))
        {
            return (ErrorRedirect("not_configured"), emptyOps);
        }

        var org = new OrgId(flow.OrgId);
        IReadOnlyList<ApprovedDestination> approved = [];
        if (await destinations.FindAsync(org, tokenEndpoint.Host, tokenEndpoint.Port, ct) is { Addresses.Count: > 0 } entry)
            approved = [ApprovedDestination.Of(entry)];

        var clientSecret = await serverStore.OpenOAuthClientSecretAsync(server, ct);

        McpOAuthTokenExchangeResult tokens;
        try
        {
            tokens = await oauthClient.ExchangeCodeAsync(
                tokenEndpoint,
                clientId,
                clientSecret,
                code!,
                redirectUri,
                flow.CodeVerifier!,
                resource,
                approved,
                ct);
        }
        catch (McpOAuthExchangeException ex)
        {
            return (ErrorRedirect(ex.ErrorCode), emptyOps);
        }

        var expiresAt = tokens.ExpiresInSeconds is { } secs ? now.AddSeconds(secs) : (DateTimeOffset?)null;
        var payload = new McpOAuthTokenPayload(tokens.AccessToken, tokens.RefreshToken, expiresAt, tokens.TokenType);
        var scopes = tokens.Scope ?? (flow.Metadata.TryGetValue("scopes", out var reqScopes) ? reqScopes : null);
        var ops = await tokenStore.PrepareReplacementAsync(org, new PersonId(flow.PersonId), server, payload, scopes, now, ct);

        var successUrl = OAuthHelpers.AppendQuery(returnBase, "oauth_connected", $"mcp:{server.Slug}");
        return (Results.Redirect(successUrl), ops);
    }
}
