namespace Meshstead.Agents;

/// <summary>Non-secret summary of a configured or stored model provider.</summary>
public sealed record ProviderSummary(string Id, string Kind, string? BaseUrl);

/// <summary>
/// Checks configured/stored model providers and their offered models without coupling Core/Tools to <c>Meshstead.Agent</c>.
/// </summary>
public interface IAgentProviderCatalog
{
    Task<bool> HasProviderAsync(string provider, CancellationToken ct);
    Task<(IReadOnlyList<string>? Models, string? Error)> ListModelsAsync(string provider, CancellationToken ct);
    Task<IReadOnlyList<ProviderSummary>> ListProvidersAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ProviderSummary>>([]);
}

public sealed class NoAgentProviderCatalog : IAgentProviderCatalog
{
    public Task<bool> HasProviderAsync(string provider, CancellationToken ct) => Task.FromResult(false);

    public Task<(IReadOnlyList<string>? Models, string? Error)> ListModelsAsync(string provider, CancellationToken ct) =>
        Task.FromResult<(IReadOnlyList<string>? Models, string? Error)>((null, null));
}
