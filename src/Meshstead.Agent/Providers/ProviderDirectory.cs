using System.Text.Json.Serialization;
using Marten;
using Meshstead.Secrets;

namespace Meshstead.Providers;

/// <summary>
/// One model provider, from the server's configuration or entered by an admin. <see cref="ApiKey"/> is the
/// plain key, here only on its way to the client and the scrubber: it is never stored, serialized, logged or
/// printed (<see cref="ToString"/> leaves it out). <see cref="Source"/> is <c>"config"</c> or
/// <c>"stored"</c>. <see cref="KeyUnreadable"/> means a key is stored but can no longer be decrypted.
/// </summary>
public sealed record ResolvedProvider(
    string Name,
    string Kind,
    string? BaseUrl,
    [property: JsonIgnore] string? ApiKey,
    string Source,
    bool KeySet,
    string? KeyLast4,
    bool KeyUnreadable)
{
    public override string ToString() =>
        $"{nameof(ResolvedProvider)} {{ Name = {Name}, Kind = {Kind}, BaseUrl = {BaseUrl}, Source = {Source}, KeySet = {KeySet}, KeyUnreadable = {KeyUnreadable} }}";
}

/// <summary>
/// The org's model providers: those in the server's configuration (<c>Meshstead:Providers</c>) and those
/// an admin stored in the app. Configuration wins over a stored provider of the same name. The store is read
/// on every call, so a saved key is used at once. Names are matched ignoring case between the two, so a
/// configured <c>DeepSeek</c> also wins over a stored <c>deepseek</c>.
/// As <see cref="IKnownSecrets"/>, it answers with every key it holds, configured or stored and decrypted.
/// </summary>
public sealed class ProviderDirectory(IReadOnlyDictionary<string, ProviderSettings> configuration, IDocumentStore store, ISecretProtector protector)
    : IKnownSecrets
{
    // Configuration keys are already case-insensitive, so no two configured names differ only by case.
    private readonly Dictionary<string, ProviderSettings> configured = new(configuration, StringComparer.OrdinalIgnoreCase);

    public const string FromConfig = "config";
    public const string FromStore = "stored";

    /// <summary>The shortest key whose last four characters are shown.</summary>
    public const int MinKeyLengthForLast4 = 12;

    /// <summary>What a turn or a model listing reports when a stored key can't be decrypted.</summary>
    public static string UnreadableKey(string name) => $"Provider '{name}' has a key that can't be read. Enter it again.";

    /// <summary>The last four characters of <paramref name="key"/>, or null when it is shorter than 12 characters.</summary>
    public static string? Last4(string? key) => key is { Length: >= MinKeyLengthForLast4 } ? key[^4..] : null;

    /// <summary>True when <paramref name="name"/> is set in the server's configuration.</summary>
    public bool IsConfigured(string name) => configured.ContainsKey(name);

    /// <summary>Every provider, configured and stored, in name order.</summary>
    public async Task<IReadOnlyList<ResolvedProvider>> ListAsync(CancellationToken ct)
    {
        await using var session = store.QuerySession();
        var stored = await session.Query<StoredProvider>().ToListAsync(ct);
        return configured.Select(c => FromConfiguration(c.Key, c.Value))
            .Concat(stored.Where(s => !configured.ContainsKey(s.Id)).Select(Resolve))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Every key in the clear: each configured key, and each stored one that decrypts. A stored provider that a
    /// configured one of the same name hides is included too, since its key is still held.
    /// </summary>
    /// <summary>A placeholder key (a local model's "sk-local") is taken out of answers and prompts only from twenty characters.</summary>
    int IKnownSecrets.ContentFloor => SecretForms.ContentMinLength;

    async Task<IReadOnlyList<string>> IKnownSecrets.ListAsync(CancellationToken ct)
    {
        await using var session = store.QuerySession();
        var stored = await session.Query<StoredProvider>().ToListAsync(ct);
        return configured.Values.Select(c => c.ApiKey)
            .Concat(stored.Select(s => Resolve(s).ApiKey))
            .OfType<string>()
            .Where(k => k.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The provider named <paramref name="name"/>, or null when there is none.</summary>
    public async Task<ResolvedProvider?> FindAsync(string name, CancellationToken ct)
    {
        if (configured.TryGetValue(name, out var settings)) return FromConfiguration(name, settings);
        await using var session = store.QuerySession();
        return await session.LoadAsync<StoredProvider>(name, ct) is { } stored ? Resolve(stored) : null;
    }

    private static ResolvedProvider FromConfiguration(string name, ProviderSettings p) =>
        new(name, p.Kind, p.BaseUrl, p.ApiKey, FromConfig, !string.IsNullOrEmpty(p.ApiKey), Last4(p.ApiKey), false);

    private ResolvedProvider Resolve(StoredProvider s)
    {
        if (string.IsNullOrEmpty(s.ProtectedKey))
            return new(s.Id, s.Kind, s.BaseUrl, null, FromStore, false, null, false);
        return protector.TryUnprotect(s.ProtectedKey, out var key)
            ? new(s.Id, s.Kind, s.BaseUrl, key, FromStore, true, s.KeyLast4, false)
            : new(s.Id, s.Kind, s.BaseUrl, null, FromStore, true, s.KeyLast4, true);
    }
}
