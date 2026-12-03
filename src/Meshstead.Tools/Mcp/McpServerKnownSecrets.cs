using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Mcp;

/// <summary>Feeds every readable MCP server auth secret into <see cref="IKnownSecrets"/> for scrubbing and host-leak checks.</summary>
public sealed class McpServerKnownSecrets(IServiceScopeFactory scopes) : IKnownSecrets
{
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<McpServerStore>().AllSecretsAsync(ct);
    }
}
