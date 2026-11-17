using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Providers;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class AdminProviderModelsEndpoint
{
    /// <summary>
    /// A 404 problem with the fixed RFC body (<see cref="Refusals.NotFound"/>; owner's default 1) for a provider name the app does not
    /// know, configured or stored. It was an empty 404 (a null answer) until Task 1.3.
    /// </summary>
    public static async Task<ProblemDetails> ValidateAsync(string name, IAgentChatClientFactory providers, CancellationToken ct) =>
        await providers.HasProviderAsync(name, ct) ? WolverineContinue.NoProblems : Refusals.NotFound();

    /// <summary>The model ids a provider offers, asked of the provider itself. Null models = any name.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/providers/{name}/models")]
    public static Task<ProviderModels> Get(string name, IAgentChatClientFactory providers, CancellationToken ct) =>
        providers.ListModelsAsync(name, ct);
}
