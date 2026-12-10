using Marten;
using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Meshstead.Connections;

/// <summary>
/// Exposes sealed org OAuth client secrets (and env fallback secrets) to <see cref="IKnownSecrets"/>
/// so agent outputs, URLs, and logs never leak them.
/// </summary>
public sealed class OAuthClientsKnownSecrets(IServiceScopeFactory scopes) : IKnownSecrets
{
    public int ContentFloor => SecretForms.ContentMinLength;

    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        var protector = scope.ServiceProvider.GetRequiredService<ISecretProtector>();
        var fallback = scope.ServiceProvider.GetRequiredService<IOptions<OAuthClientFallbackOptions>>().Value;

        var secrets = new List<string>();
        var configs = await session.Query<OAuthClientsConfig>().ToListAsync(ct);
        foreach (var cfg in configs)
        {
            foreach (var entry in cfg.Apps.Values)
                TryAddEntry(entry, protector, secrets);
        }

        foreach (var entry in fallback.Providers.Values)
        {
            if (!string.IsNullOrWhiteSpace(entry.ClientSecret))
                secrets.Add(entry.ClientSecret.Trim());
        }

        return secrets;
    }

    private static void TryAddEntry(OAuthAppEntry? entry, ISecretProtector protector, List<string> secrets)
    {
        if (entry is null || string.IsNullOrEmpty(entry.EncryptedClientSecret)) return;
        if (protector.TryUnprotect(entry.EncryptedClientSecret, out var plain) && !string.IsNullOrEmpty(plain))
            secrets.Add(plain);
    }
}
