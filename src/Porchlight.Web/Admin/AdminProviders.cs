using Microsoft.AspNetCore.Authorization;
using Porchlight.Web.Auth;
using Wolverine.Http;

namespace Porchlight.Web.Admin;

public static class AdminProvidersEndpoint
{
    /// <summary>Names of configured model providers. Never their URLs or keys.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/providers")]
    public static IReadOnlyList<string> Get(IConfiguration config) =>
        ProviderConfiguration.Read(config).Keys.Order(StringComparer.Ordinal).ToList();
}
