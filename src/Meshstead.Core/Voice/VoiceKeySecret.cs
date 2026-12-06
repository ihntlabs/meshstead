using Marten;
using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Voice;

/// <summary>
/// Exposes every configured voice API key (from <see cref="VoiceDefaults"/> and stored <see cref="VoiceSettings"/>)
/// to <see cref="IKnownSecrets"/> so agent outputs and URLs never leak them.
/// </summary>
public sealed class VoiceKeySecret(IServiceScopeFactory scopes, VoiceDefaults defaults) : IKnownSecrets
{
    public int ContentFloor => SecretForms.ContentMinLength;

    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        var keys = new List<string>(defaults.AllApiKeys());
        var seen = new HashSet<string>(keys, StringComparer.Ordinal);

        await using var scope = scopes.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        var protector = scope.ServiceProvider.GetRequiredService<ISecretProtector>();

        var settings = await session.Query<VoiceSettings>()
            .Where(s => s.SttProtectedKey != null || s.TtsProtectedKey != null)
            .ToListAsync(ct);

        foreach (var setting in settings)
        {
            AddIfReadable(setting.SttProtectedKey, protector, keys, seen);
            AddIfReadable(setting.TtsProtectedKey, protector, keys, seen);
        }

        return keys;
    }

    private static void AddIfReadable(string? protectedKey, ISecretProtector protector, List<string> keys, HashSet<string> seen)
    {
        if (string.IsNullOrEmpty(protectedKey))
            return;
        if (protector.TryUnprotect(protectedKey, out var plain) && !string.IsNullOrEmpty(plain) && seen.Add(plain))
            keys.Add(plain);
    }
}
