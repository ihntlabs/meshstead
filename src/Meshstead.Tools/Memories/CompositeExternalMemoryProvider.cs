using Marten;
using Meshstead.Memories;

namespace Meshstead.Tools.Memories;

/// <summary>
/// Routes <see cref="IExternalMemoryProvider"/> operations to <see cref="HttpExternalMemoryProvider"/> (Hindsight)
/// or <see cref="McpExternalMemoryProvider"/> (MCP server hook) based on the organization's <see cref="ExternalMemoryConfig"/>.
/// </summary>
public sealed class CompositeExternalMemoryProvider(
    IDocumentStore store,
    HttpExternalMemoryProvider httpProvider,
    McpExternalMemoryProvider mcpProvider) : IExternalMemoryProvider
{
    public async Task<ExternalMemoryRecallResult> RecallAsync(ExternalMemoryRecallRequest request, CancellationToken ct)
    {
        var kind = await LoadKindAsync(request.OrgId, ct);
        return kind switch
        {
            ExternalMemoryProviderKind.Hindsight => await httpProvider.RecallAsync(request, ct),
            ExternalMemoryProviderKind.Mcp => await mcpProvider.RecallAsync(request, ct),
            _ => ExternalMemoryRecallResult.NotConfigured,
        };
    }

    public async Task<bool> RetainAsync(ExternalMemoryRetainRequest request, CancellationToken ct)
    {
        var kind = await LoadKindAsync(request.OrgId, ct);
        return kind switch
        {
            ExternalMemoryProviderKind.Hindsight => await httpProvider.RetainAsync(request, ct),
            ExternalMemoryProviderKind.Mcp => await mcpProvider.RetainAsync(request, ct),
            _ => false,
        };
    }

    public async Task<ExternalMemoryForgetResult> ForgetAsync(ExternalMemoryForgetRequest request, CancellationToken ct)
    {
        var kind = await LoadKindAsync(request.OrgId, ct);
        return kind switch
        {
            ExternalMemoryProviderKind.Hindsight => await httpProvider.ForgetAsync(request, ct),
            ExternalMemoryProviderKind.Mcp => await mcpProvider.ForgetAsync(request, ct),
            _ => ExternalMemoryForgetResult.NotConfigured,
        };
    }

    public Task<ExternalMemoryHealthResult> CheckHealthAsync(ExternalMemoryConfig config, CancellationToken ct) =>
        config.ProviderKind switch
        {
            ExternalMemoryProviderKind.Hindsight => httpProvider.CheckHealthAsync(config, ct),
            ExternalMemoryProviderKind.Mcp => mcpProvider.CheckHealthAsync(config, ct),
            _ => Task.FromResult(new ExternalMemoryHealthResult(Configured: false, Reachable: false, StatusCode: null, LatencyMs: 0)),
        };

    public async Task<bool> ConsolidateAsync(Guid orgId, string bankKey, CancellationToken ct)
    {
        var kind = await LoadKindAsync(orgId, ct);
        return kind == ExternalMemoryProviderKind.Hindsight && await httpProvider.ConsolidateAsync(orgId, bankKey, ct);
    }

    private async Task<ExternalMemoryProviderKind> LoadKindAsync(Guid orgId, CancellationToken ct)
    {
        await using var session = store.QuerySession();
        var config = await session.LoadAsync<ExternalMemoryConfig>(orgId, ct);
        return config?.ProviderKind ?? ExternalMemoryProviderKind.None;
    }
}
