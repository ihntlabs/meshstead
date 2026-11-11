using Microsoft.AspNetCore.Authorization;
using Meshstead.Providers;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class AdminProvidersEndpoint
{
    /// <summary>Names of the model providers, configured and stored, in name order. Never their URLs or keys.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/providers")]
    public static async Task<IReadOnlyList<string>> Get(ProviderDirectory directory, CancellationToken ct) =>
        (await directory.ListAsync(ct)).Select(p => p.Name).ToList();
}
