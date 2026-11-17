using Marten;
using Meshstead.Search;
using Meshstead.Secrets;

namespace Meshstead.Tools;

/// <summary>
/// Every org's search key as a held secret: the decrypted key of each stored <see cref="SearchSetting"/> that has one. Through it the
/// agent takes the key out of every call's arguments before the call is stored or sent, and <c>web_fetch</c> refuses an address that
/// carries it. A key that can't be decrypted is left out: nothing can use it. Read on every call, so a key saved a moment ago is included.
/// </summary>
public sealed class SearchKeySecret(IDocumentStore store, ISecretProtector protector) : IKnownSecrets
{
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        await using var session = store.QuerySession();
        var settings = await session.Query<SearchSetting>().Where(s => s.ProtectedKey != null).ToListAsync(ct);
        var keys = new List<string>();
        foreach (var setting in settings)
            if (protector.TryUnprotect(setting.ProtectedKey!, out var key) && key.Length > 0 && !keys.Contains(key, StringComparer.Ordinal))
                keys.Add(key);
        return keys;
    }
}
