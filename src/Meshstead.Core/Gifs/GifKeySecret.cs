using Marten;
using Meshstead.Secrets;

namespace Meshstead.Gifs;

/// <summary>
/// Every org's KLIPY app key as a held secret: the decrypted key of each stored <see cref="GifSetting"/>
/// that has one. Registered as <see cref="IKnownSecrets"/> so prompts, tool arguments, and errors never leak it.
/// </summary>
public sealed class GifKeySecret(IDocumentStore store, ISecretProtector protector) : IKnownSecrets
{
    public int ContentFloor => SecretForms.ContentMinLength;

    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        await using var session = store.QuerySession();
        var settings = await session.Query<GifSetting>().Where(s => s.ProtectedKey != null).ToListAsync(ct);
        var keys = new List<string>();
        foreach (var setting in settings)
        {
            if (protector.TryUnprotect(setting.ProtectedKey!, out var key)
                && key.Length > 0
                && !keys.Contains(key, StringComparer.Ordinal))
            {
                keys.Add(key);
            }
        }
        return keys;
    }
}
