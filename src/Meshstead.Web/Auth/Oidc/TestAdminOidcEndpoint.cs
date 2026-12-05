using Marten;
using Meshstead.Auth;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Auth.Oidc;

public sealed record TestAdminOidcRequest(string? IssuerUrl = null);

/// <summary>Discovery probe result for the admin Test button. Contains only operational booleans, numbers, and endpoint URLs.</summary>
public sealed record OidcDiscoveryTestView(
    bool Configured,
    bool Reachable,
    int? StatusCode,
    long LatencyMs,
    string? AuthorizationEndpoint,
    string? TokenEndpoint,
    int JwkCount);

public static class TestAdminOidcEndpoint
{
    public static Task<OidcProviderConfig?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<OidcProviderConfig>(caller.OrgId, ct);

    public static ProblemDetails Validate(TestAdminOidcRequest? request, [NotBody] OidcProviderConfig? existing)
    {
        var issuer = !string.IsNullOrWhiteSpace(request?.IssuerUrl) ? request.IssuerUrl : existing?.IssuerUrl;
        if (string.IsNullOrWhiteSpace(issuer))
            return WolverineContinue.NoProblems;

        if (!OidcClient.IsValidEndpointUrl(issuer, out _))
            return Refusals.BadRequest(PutAdminOidcEndpoint.InvalidIssuerUrl);

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/oidc/test")]
    public static async Task<OidcDiscoveryTestView> Post(
        TestAdminOidcRequest? request,
        [NotBody] OidcProviderConfig? existing,
        OidcClient oidcClient,
        CancellationToken ct)
    {
        var issuer = !string.IsNullOrWhiteSpace(request?.IssuerUrl) ? request.IssuerUrl : existing?.IssuerUrl;
        if (string.IsNullOrWhiteSpace(issuer))
            return new OidcDiscoveryTestView(false, false, null, 0, null, null, 0);

        var result = await oidcClient.TestDiscoveryAsync(issuer, ct);
        return new OidcDiscoveryTestView(
            Configured: true,
            Reachable: result.Reachable,
            StatusCode: result.StatusCode,
            LatencyMs: result.LatencyMs,
            AuthorizationEndpoint: result.AuthorizationEndpoint,
            TokenEndpoint: result.TokenEndpoint,
            JwkCount: result.JwkCount);
    }
}
