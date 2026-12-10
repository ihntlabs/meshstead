using Marten;
using Meshstead.Auth;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Auth.Oidc;

public sealed record ReverifyOidcRequest(string? ReturnUrl = null);

public sealed record ReverifyOidcResponse(string AuthorizeUrl);

public static class ReverifyOidcEndpoint
{
    public const string NotLinkedTitle = "Your account is not linked to the current single sign-on provider.";

    public static async Task<(OidcProviderConfig? Config, ExternalLoginLink? Link)> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var configTask = batch.Load<OidcProviderConfig>(caller.OrgId);
        var linkTask = batch.Query<ExternalLoginLink>()
            .FirstOrDefault(l => l.OrgId == caller.OrgId && l.PersonId == caller.Id);
        await batch.Execute(ct);
        return (await configTask, await linkTask);
    }

    public static ProblemDetails Validate(
        ReverifyOidcRequest? cmd,
        [NotBody] OidcProviderConfig? config,
        [NotBody] ExternalLoginLink? link)
    {
        if (!string.IsNullOrEmpty(cmd?.ReturnUrl) && !OidcHelpers.IsSafeLocalReturnUrl(cmd.ReturnUrl))
            return Refusals.BadRequest(OidcStartEndpoint.InvalidReturnUrlTitle);

        if (config is null || !config.IsEffectiveEnabled)
            return new ProblemDetails { Status = StatusCodes.Status404NotFound, Title = OidcStartEndpoint.NotConfiguredTitle };

        if (link is null || !string.Equals(link.Issuer, config.IssuerUrl, StringComparison.Ordinal))
            return Refusals.BadRequest(NotLinkedTitle);

        return WolverineContinue.NoProblems;
    }

    [EnableRateLimiting(PasswordRateLimit.Policy)]
    [WolverinePost("/api/me/reverify/oidc")]
    public static async Task<(IResult, IStorageAction<OidcFlowState>)> Post(
        ReverifyOidcRequest? cmd,
        [NotBody] Person caller,
        [NotBody] OidcProviderConfig? config,
        OidcClient oidcClient,
        PublicUrl publicUrl,
        HttpContext httpContext,
        TimeProvider clock,
        CancellationToken ct)
    {
        OidcDiscoveryDocument discovery;
        try
        {
            discovery = await oidcClient.DiscoverAsync(config!.IssuerUrl, forceRefresh: false, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return (Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Could not reach the identity provider."), Storage.Nothing<OidcFlowState>());
        }

        var safeReturn = string.IsNullOrEmpty(cmd?.ReturnUrl) ? "/settings/account?tab=sign-in" : cmd.ReturnUrl;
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
            codeVerifier,
            prompt: "login",
            maxAge: 0);

        OidcHelpers.SetCorrelationCookie(httpContext, correlationToken, expiresAt);

        var flow = new OidcFlowState
        {
            Id = state,
            OrgId = caller.OrgId,
            Nonce = nonce,
            CodeVerifier = codeVerifier,
            CorrelationToken = correlationToken,
            ReturnUrl = safeReturn,
            ReauthPersonId = caller.Id,
            ExpiresAt = expiresAt,
        };

        return (Results.Ok(new ReverifyOidcResponse(authorizeUrl)), Storage.Insert(flow));
    }
}
