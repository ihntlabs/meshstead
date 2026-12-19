using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.A2a;

/// <summary>
/// Registers active A2A peer auth tokens as <see cref="IKnownSecrets"/> so Wall-3 output/log scrubbing
/// (<c>AnswerText.Clean</c>) removes them across all responses, streams, prompts, and transcripts.
/// </summary>
public sealed class A2aKnownSecrets(IServiceScopeFactory scopes) : IKnownSecrets
{
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<A2aAgentSecretStore>().AllSecretsAsync(ct);
    }
}
