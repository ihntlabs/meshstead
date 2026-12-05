using Marten;
using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Auth;

/// <summary>
/// Exposes the sealed OIDC client secret to <see cref="IKnownSecrets"/> so agent outputs and URLs never leak it.
/// </summary>
public sealed class OidcKnownSecrets(IServiceScopeFactory scopes) : IKnownSecrets
{
    public int ContentFloor => SecretForms.ContentMinLength;

    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        var protector = scope.ServiceProvider.GetRequiredService<ISecretProtector>();

        var configs = await session.Query<OidcProviderConfig>().ToListAsync(ct);
        var secrets = new List<string>();
        foreach (var cfg in configs)
        {
            if (string.IsNullOrEmpty(cfg.EncryptedClientSecret)) continue;
            if (protector.TryUnprotect(cfg.EncryptedClientSecret, out var plain) && !string.IsNullOrEmpty(plain))
                secrets.Add(plain);
        }
        return secrets;
    }
}
