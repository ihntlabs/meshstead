using Marten;
using Meshstead.Memories;
using Meshstead.Secrets;

namespace Meshstead.Tools;

/// <summary>
/// Every org's external memory API key as a held secret: the decrypted key of each stored <see cref="ExternalMemoryConfig"/>
/// that has one, so the agent scrubs it from tool arguments and <c>web_fetch</c> refuses addresses carrying it.
/// </summary>
public sealed class ExternalMemoryKeySecret(IDocumentStore store, ISecretProtector protector) : IKnownSecrets
{
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        await using var session = store.QuerySession();
        var configs = await session.Query<ExternalMemoryConfig>().Where(c => c.EncryptedApiKey != null).ToListAsync(ct);
        var keys = new List<string>();
        foreach (var config in configs)
        {
            if (protector.TryUnprotect(config.EncryptedApiKey!, out var key) && key.Length > 0 && !keys.Contains(key, StringComparer.Ordinal))
                keys.Add(key);
        }
        return keys;
    }
}
