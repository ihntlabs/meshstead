using Microsoft.AspNetCore.Authorization;
using Porchlight.Providers;
using Porchlight.Web.Auth;
using Wolverine.Http;

namespace Porchlight.Web.Admin;

public static class AdminProviderModelsEndpoint
{
    /// <summary>The model ids a provider offers, asked of the provider itself. Null models = any name.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/providers/{name}/models")]
    public static async Task<ProviderModels?> Get(string name, IAgentChatClientFactory providers, CancellationToken ct) =>
        providers.HasProvider(name) ? await providers.ListModelsAsync(name, ct) : null;
}
