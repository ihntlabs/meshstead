using Microsoft.AspNetCore.Mvc;
using Meshstead.Agents;
using Meshstead.Providers;
using Meshstead.Tools;

namespace Meshstead.Web.Admin;

internal static class AgentRules
{
    public const int MaxSoulLength = AgentValidation.MaxSoulLength;
    public const int MinContextWindow = AgentValidation.MinContextWindow;
    public const int MaxContextWindow = AgentValidation.MaxContextWindow;

    public static bool RoleInvalid(string? role) => AgentValidation.RoleInvalid(role);

    private static ProblemDetails? BadRequest(string? error) =>
        error is null ? null : new ProblemDetails { Status = 400, Title = error };

    public static async Task<ProblemDetails?> CheckAsync(string displayName, string? soul, string? role, string provider, string model,
        IAgentChatClientFactory providers, IReadOnlyList<string>? tools, int? contextWindow, int? commandSeconds, IToolCatalog catalog,
        CancellationToken ct, IReadOnlySet<string>? extraTools = null) =>
        BadRequest(await AgentValidation.CheckAsync(displayName, soul, role, provider, model, new ChatClientProviderCatalog(providers),
            tools, contextWindow, commandSeconds, catalog, ct, extraTools));

    public static async Task<ProblemDetails?> CheckFallbacksAsync(string provider, string model, IReadOnlyList<ProviderChoice>? fallbacks,
        IAgentChatClientFactory providers, CancellationToken ct) =>
        BadRequest(await AgentValidation.CheckFallbacksAsync(provider, model, fallbacks, new ChatClientProviderCatalog(providers), ct));

    public static async Task<ProblemDetails?> CheckEscalationModelAsync(string provider, string model, ProviderChoice? escalationModel,
        IAgentChatClientFactory providers, CancellationToken ct) =>
        BadRequest(await AgentValidation.CheckEscalationModelAsync(provider, model, escalationModel, new ChatClientProviderCatalog(providers), ct));

    public static ProblemDetails? CheckModelRouting(ModelRoutingPolicy? routing, ProviderChoice? escalationModel) =>
        BadRequest(AgentValidation.CheckModelRouting(routing, escalationModel));

    public static ProviderChoice? StoredEscalationModel(ProviderChoice? escalationModel) =>
        AgentValidation.StoredEscalationModel(escalationModel);

    public static List<ProviderChoice> StoredFallbacks(IEnumerable<ProviderChoice>? fallbacks) =>
        AgentValidation.StoredFallbacks(fallbacks);

    public static List<string> StoredTools(IEnumerable<string>? tools) =>
        AgentValidation.StoredTools(tools);

    public static async Task<ProblemDetails?> CheckModelAsync(string provider, string model, IAgentChatClientFactory providers, CancellationToken ct) =>
        BadRequest(await AgentValidation.CheckModelAsync(provider, model, new ChatClientProviderCatalog(providers), ct));

    internal sealed class ChatClientProviderCatalog(IAgentChatClientFactory inner, Meshstead.Providers.ProviderDirectory? directory = null) : IAgentProviderCatalog
    {
        public Task<bool> HasProviderAsync(string provider, CancellationToken ct) =>
            inner.HasProviderAsync(provider, ct);

        public async Task<(IReadOnlyList<string>? Models, string? Error)> ListModelsAsync(string provider, CancellationToken ct)
        {
            var result = await inner.ListModelsAsync(provider, ct);
            return (result.Models, result.Error);
        }

        public async Task<IReadOnlyList<ProviderSummary>> ListProvidersAsync(CancellationToken ct)
        {
            if (directory is null) return [];
            var all = await directory.ListAsync(ct);
            return all.Select(p => new ProviderSummary(p.Name, p.Kind, p.BaseUrl)).ToList();
        }
    }
}
