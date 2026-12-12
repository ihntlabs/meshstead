using Meshstead.Providers;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record DiscoverLocalProvidersRequest(string? CustomBaseUrl = null);

public static class DiscoverLocalProvidersEndpoint
{
    public const string InvalidLocalUrlMessage =
        "Address must be a local http or https URL (localhost, host.docker.internal, or a private LAN IP; link-local metadata addresses are not allowed).";

    public static ProblemDetails Validate(DiscoverLocalProvidersRequest? cmd)
    {
        if (!string.IsNullOrWhiteSpace(cmd?.CustomBaseUrl)
            && !LocalProviderDiscovery.IsAllowedLocalProviderUrl(cmd.CustomBaseUrl))
        {
            return Refusals.BadRequest(InvalidLocalUrlMessage);
        }

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/providers/discover-local")]
    public static Task<LocalProviderDiscoveryResponse> Post(
        DiscoverLocalProvidersRequest? cmd,
        LocalProviderDiscovery discovery,
        CancellationToken ct) =>
        discovery.DiscoverAsync(cmd?.CustomBaseUrl, ct);
}
