using Microsoft.AspNetCore.Authorization;
using Meshstead.Providers;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class AdminProviderModelsEndpoint
{
    /// <summary>The model ids a provider offers, asked of the provider itself. Null models = any name.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/providers/{name}/models")]
    public static async Task<ProviderModels?> Get(string name, IAgentChatClientFactory providers, CancellationToken ct) =>
        await providers.HasProviderAsync(name, ct) ? await providers.ListModelsAsync(name, ct) : null;
}
