using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.WorkspaceBindings;

/// <summary>Feeds every readable SSH workspace target private key fragment into <see cref="IKnownSecrets"/> for Wall-3 scrubbing.</summary>
public sealed class SshTargetKnownSecrets(IServiceScopeFactory scopes) : IKnownSecrets
{
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SshWorkspaceTargetStore>().AllSecretsAsync(ct);
    }
}
