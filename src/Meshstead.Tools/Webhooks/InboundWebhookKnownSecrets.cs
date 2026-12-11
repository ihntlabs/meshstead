using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Webhooks;

/// <summary>Feeds all active and overlapping inbound webhook signing secrets into <see cref="IKnownSecrets"/> for scrubbing.</summary>
public sealed class InboundWebhookKnownSecrets(IServiceScopeFactory scopes) : IKnownSecrets
{
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<InboundWebhookStore>().AllSecretsAsync(ct);
    }
}
