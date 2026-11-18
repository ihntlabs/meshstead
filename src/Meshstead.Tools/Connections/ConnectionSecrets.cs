using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Connections;

/// <summary>
/// The secret of every readable connection, as a source of the secrets this install holds and must not send out
/// (<see cref="IKnownSecrets"/>): <c>web_fetch</c> refuses an address that carries one, and the agent takes one out of a call's arguments.
/// Install-wide, so a token is never sent out in an address whoever holds it. Asked afresh on every call, so a connection saved a moment
/// ago is included; one that cannot be read is skipped.
/// </summary>
public sealed class ConnectionSecrets(IServiceScopeFactory scopes) : IKnownSecrets
{
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ConnectionStore>().AllSecretsAsync(ct);
    }
}
