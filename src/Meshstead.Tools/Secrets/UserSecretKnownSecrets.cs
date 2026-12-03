using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Secrets;

/// <summary>Feeds every readable saved <see cref="UserSecret"/> value into <see cref="IKnownSecrets"/> for scrubbing and egress checks.</summary>
public sealed class UserSecretKnownSecrets(IServiceScopeFactory scopes) : IKnownSecrets
{
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<UserSecretStore>().AllSecretsAsync(ct);
    }
}
