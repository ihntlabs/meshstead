using Marten;
using Meshstead.Auth;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Auth.Oidc;

public sealed record LinkOidcRequest(string? ReturnUrl = null);

public sealed record LinkOidcResponse(string AuthorizeUrl);

public static class LinkOidcEndpoint
{
    public static Task<OidcProviderConfig?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<OidcProviderConfig>(caller.OrgId, ct);

    public static ProblemDetails Validate(LinkOidcRequest? cmd, [NotBody] OidcProviderConfig? config)
    {
        if (!string.IsNullOrEmpty(cmd?.ReturnUrl) && !OidcHelpers.IsSafeLocalReturnUrl(cmd.ReturnUrl))
            return Refusals.BadRequest(OidcStartEndpoint.InvalidReturnUrlTitle);

        if (config is null || !config.Enabled || string.IsNullOrWhiteSpace(config.IssuerUrl) || string.IsNullOrWhiteSpace(config.ClientId))
            return new ProblemDetails { Status = StatusCodes.Status404NotFound, Title = OidcStartEndpoint.NotConfiguredTitle };

        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/me/oidc/link")]
    public static async Task<(LinkOidcResponse, Insert<OidcFlowState>)> Post(
        LinkOidcRequest? cmd,
        [NotBody] Person caller,
        [NotBody] OidcProviderConfig? config,
        OidcClient oidcClient,
        PublicUrl publicUrl,
        HttpContext httpContext,
        TimeProvider clock,
        CancellationToken ct)
    {
        var safeReturn = string.IsNullOrEmpty(cmd?.ReturnUrl) ? "/settings/sign-in" : cmd.ReturnUrl;
        var state = PkceHelper.GenerateToken();
        var nonce = PkceHelper.GenerateToken();
        var codeVerifier = PkceHelper.GenerateCodeVerifier();
        var correlationToken = PkceHelper.GenerateToken();
        var expiresAt = clock.GetUtcNow() + OidcHelpers.FlowStateTtl;

        var discovery = await oidcClient.DiscoverAsync(config!.IssuerUrl, forceRefresh: false, ct);
        var authorizeUrl = OidcClient.BuildAuthorizationUrl(
            discovery,
            config.ClientId,
            OidcHelpers.CallbackUrl(publicUrl),
            config.Scopes,
            state,
            nonce,
            codeVerifier);

        OidcHelpers.SetCorrelationCookie(httpContext, correlationToken, expiresAt);

        var flow = new OidcFlowState
        {
            Id = state,
            OrgId = caller.OrgId,
            Nonce = nonce,
            CodeVerifier = codeVerifier,
            CorrelationToken = correlationToken,
            ReturnUrl = safeReturn,
            LinkPersonId = caller.Id,
            ExpiresAt = expiresAt,
        };

        return (new LinkOidcResponse(authorizeUrl), Storage.Insert(flow));
    }
}
