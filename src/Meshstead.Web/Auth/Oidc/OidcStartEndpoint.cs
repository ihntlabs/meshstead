using Marten;
using Meshstead.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Auth.Oidc;

public static class OidcStartEndpoint
{
    public const string InvalidReturnUrlTitle = "Return URL must be a local relative path.";
    public const string NotConfiguredTitle = "Single sign-on is not enabled for this organization.";

    public static async Task<OidcProviderConfig?> LoadAsync(IQuerySession session, CancellationToken ct)
    {
        var (_, config) = await OidcHelpers.LoadOrgConfigAsync(session, ct);
        return config;
    }

    public static ProblemDetails Validate(string? returnUrl)
    {
        if (!string.IsNullOrEmpty(returnUrl) && !OidcHelpers.IsSafeLocalReturnUrl(returnUrl))
            return Refusals.BadRequest(InvalidReturnUrlTitle);

        return WolverineContinue.NoProblems;
    }

    [AllowAnonymous]
    [WolverineGet("/api/auth/oidc/start")]
    public static async Task<(IResult, IStorageAction<OidcFlowState>)> Get(
        string? returnUrl,
        [NotBody] OidcProviderConfig? config,
        OidcClient oidcClient,
        PublicUrl publicUrl,
        HttpContext httpContext,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (config is null || !config.IsEffectiveEnabled)
            return (Results.Redirect(OidcHelpers.ErrorRedirectUrl(httpContext, null, OidcErrorCodes.NotConfigured)), Storage.Nothing<OidcFlowState>());

        OidcDiscoveryDocument discovery;
        try
        {
            discovery = await oidcClient.DiscoverAsync(config.IssuerUrl, forceRefresh: false, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return (Results.Redirect(OidcHelpers.ErrorRedirectUrl(httpContext, null, OidcErrorCodes.ProviderUnreachable)), Storage.Nothing<OidcFlowState>());
        }

        var safeReturn = string.IsNullOrEmpty(returnUrl) ? "/" : returnUrl;
        var state = PkceHelper.GenerateToken();
        var nonce = PkceHelper.GenerateToken();
        var codeVerifier = PkceHelper.GenerateCodeVerifier();
        var correlationToken = PkceHelper.GenerateToken();
        var expiresAt = clock.GetUtcNow() + OidcHelpers.FlowStateTtl;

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
            OrgId = config.OrgId,
            Nonce = nonce,
            CodeVerifier = codeVerifier,
            CorrelationToken = correlationToken,
            ReturnUrl = safeReturn,
            ExpiresAt = expiresAt,
        };

        return (Results.Redirect(authorizeUrl), Storage.Insert(flow));
    }
}
