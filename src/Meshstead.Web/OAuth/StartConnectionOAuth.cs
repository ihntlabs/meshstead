using Marten;
using Meshstead.Auth;
using Meshstead.Connections;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Web.Connections;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.OAuth;

public sealed record StartConnectionOAuthInput(string? ScopePreset = null, string? ReturnUrl = null);

public static class StartConnectionOAuthEndpoint
{
    public sealed record PreparedStart(
        OAuthConnectFlowState Flow,
        string AuthorizeUrl);

    public static async Task<(ProblemDetails, PreparedStart?)> LoadAsync(
        string kind,
        StartConnectionOAuthInput? input,
        [NotBody] Person caller,
        IQuerySession session,
        IEnumerable<IConnectionKind> kinds,
        IPluginCatalog plugins,
        IOAuthClientResolver resolver,
        SecretKey key,
        PublicUrl publicUrl,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (!key.Present)
            return (new ProblemDetails { Status = StatusCodes.Status503ServiceUnavailable, Title = GitConnectionProblems.NoKey }, null);

        var oauthKind = kinds
            .OfType<IOAuthConnectionKind>()
            .FirstOrDefault(k => string.Equals(k.Id, kind, StringComparison.OrdinalIgnoreCase));
        if (oauthKind is null)
            return (Refusals.NotFound(), null);

        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        if (org is not null && !org.IsPluginEnabled(plugins.PluginOfConnectionKind(oauthKind.Id)))
            return (Refusals.Forbidden(), null);

        var descriptor = oauthKind.OAuth;
        var client = await resolver.ResolveAsync(caller.OrgId, descriptor.Id, ct);
        if (client is null)
            return (Refusals.BadRequest($"{oauthKind.DisplayName} OAuth is not configured by an administrator."), null);

        string? scopeValue = null;
        string? scopePreset = null;
        if (descriptor.ScopeOptions is { Count: > 0 } options)
        {
            var requested = string.IsNullOrWhiteSpace(input?.ScopePreset) ? options[0].Id : input!.ScopePreset.Trim();
            var matched = options.FirstOrDefault(o => string.Equals(o.Id, requested, StringComparison.OrdinalIgnoreCase));
            if (matched is null)
                return (Refusals.BadRequest("Unsupported OAuth scope preset."), null);
            scopeValue = matched.Scope;
            scopePreset = matched.Id;
        }

        var state = PkceHelper.GenerateToken();
        var corr = PkceHelper.GenerateToken();
        var now = clock.GetUtcNow();

        string? verifier = null;
        string? challenge = null;
        if (descriptor.UsePkce)
        {
            verifier = PkceHelper.GenerateCodeVerifier();
            challenge = PkceHelper.ComputeS256Challenge(verifier);
        }

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["kind"] = oauthKind.Id,
        };
        if (scopePreset is not null)
            metadata["scopePreset"] = scopePreset;

        var flow = new OAuthConnectFlowState
        {
            Id = state,
            OrgId = caller.OrgId,
            PersonId = caller.Id,
            ProviderId = descriptor.Id,
            CodeVerifier = verifier,
            CorrelationToken = corr,
            ReturnUrl = OAuthHelpers.SafeReturnUrl(input?.ReturnUrl, descriptor.DefaultReturnUrl ?? "/settings/integrations?tab=connections"),
            ExpiresAt = now.Add(OAuthHelpers.FlowStateTtl),
            Metadata = metadata,
        };

        var redirectUri = OAuthHelpers.CallbackUrl(publicUrl, descriptor);
        var authorizeUrl = descriptor.AuthorizeEndpoint
            + $"?client_id={Uri.EscapeDataString(client.ClientId)}"
            + $"&redirect_uri={Uri.EscapeDataString(redirectUri)}"
            + "&response_type=code"
            + (scopeValue is not null ? $"&scope={Uri.EscapeDataString(scopeValue)}" : "")
            + $"&state={Uri.EscapeDataString(state)}"
            + (challenge is not null ? $"&code_challenge={Uri.EscapeDataString(challenge)}&code_challenge_method=S256" : "");

        return (WolverineContinue.NoProblems, new PreparedStart(flow, authorizeUrl));
    }

    [WolverinePost("/api/oauth/connections/{kind}/start")]
    public static (OAuthStartResponse, Insert<OAuthConnectFlowState>) Post(
        string kind,
        StartConnectionOAuthInput? input,
        [NotBody] Person caller,
        [NotBody] PreparedStart prepared,
        HttpContext httpContext)
    {
        OAuthHelpers.SetCorrelationCookie(httpContext, prepared.Flow.CorrelationToken, prepared.Flow.ExpiresAt);
        return (new OAuthStartResponse(prepared.AuthorizeUrl), Storage.Insert(prepared.Flow));
    }
}
