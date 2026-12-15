using Marten;
using Marten.Schema;
using Meshstead.ImageGen;
using Meshstead.Memories;
using Meshstead.Providers;
using Meshstead.Providers.Gemini;
using Meshstead.Voice;
using Microsoft.Extensions.Logging;

namespace Meshstead.Web;

/// <summary>
/// Upgrades stored Google Gemini providers from the legacy <c>openai-compatible</c> (<c>/v1beta/openai</c>) shim to the
/// native <c>gemini</c> provider kind. Idempotent: already-migrated rows and providers referenced as
/// <c>openai-compatible</c> by Embeddings, Voice, or ImageGen are left untouched.
/// </summary>
public static class GeminiProviderUpgrade
{
    internal const string LegacyOpenAiUrl = "https://generativelanguage.googleapis.com/v1beta/openai";

    public static async Task<int> RunAsync(IDocumentStore store, TimeProvider clock, CancellationToken ct, ILogger? log = null)
    {
        await using var session = store.LightweightSession();
        var openAiProviders = await session.Query<StoredProvider>()
            .Where(p => p.Kind == ProviderKinds.OpenAiCompatible)
            .ToListAsync(ct);

        var normalizedLegacy = ProviderPresets.NormalizeUrlForCompare(LegacyOpenAiUrl);
        var candidates = openAiProviders
            .Where(p => string.Equals(ProviderPresets.NormalizeUrlForCompare(p.BaseUrl), normalizedLegacy, StringComparison.Ordinal))
            .ToList();
        if (candidates.Count == 0) return 0;

        var orgIds = candidates.Select(p => p.OrgId).Distinct().ToList();
        var voiceIds = orgIds.Select(VoiceSettings.IdFor).ToList();

        var embeddings = await session.Query<EmbeddingConfig>().Where(e => orgIds.Contains(e.OrgId)).ToListAsync(ct);
        var voices = await session.Query<VoiceSettings>().Where(v => voiceIds.Contains(v.Id)).ToListAsync(ct);
        var imageGens = await session.Query<ImageGenSetting>().Where(i => orgIds.Contains(i.Id)).ToListAsync(ct);

        var protectedNames = new HashSet<(Guid OrgId, string Name)>(OrgNameComparer.Instance);
        foreach (var e in embeddings)
        {
            if (!e.Disabled && !string.IsNullOrWhiteSpace(e.Provider))
                protectedNames.Add((e.OrgId, e.Provider.Trim()));
        }
        foreach (var v in voices)
        {
            if (v.SttEnabled && VoiceProviderKinds.Normalize(v.SttKind) == VoiceProviderKinds.Provider && !string.IsNullOrWhiteSpace(v.SttProvider))
                protectedNames.Add((v.OrgId, v.SttProvider.Trim()));
            if (v.TtsEnabled && VoiceProviderKinds.Normalize(v.TtsKind) == VoiceProviderKinds.Provider && !string.IsNullOrWhiteSpace(v.TtsProvider))
                protectedNames.Add((v.OrgId, v.TtsProvider.Trim()));
        }
        foreach (var i in imageGens)
        {
            if (!i.Disabled && string.Equals(i.Kind, ImageGenSetting.Provider, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(i.ProviderName))
                protectedNames.Add((i.Id, i.ProviderName.Trim()));
        }

        var now = clock.GetUtcNow();
        var changed = 0;
        foreach (var p in candidates)
        {
            if (protectedNames.Contains((p.OrgId, p.Id)))
            {
                log?.LogWarning(
                    "StoredProvider '{Provider}' (org {OrgId}) uses the legacy Gemini OpenAI-compatible URL but is referenced by Embeddings/Voice/ImageGen; skipping automatic native Gemini upgrade.",
                    p.Id, p.OrgId);
                continue;
            }

            p.Kind = ProviderKinds.Gemini;
            p.BaseUrl = GeminiEndpoint.DefaultBaseUrl;
            p.UpdatedAt = now;
            session.Store(p);
            changed++;
        }

        if (changed > 0)
            await session.SaveChangesAsync(ct);
        return changed;
    }

    private sealed class OrgNameComparer : IEqualityComparer<(Guid OrgId, string Name)>
    {
        public static readonly OrgNameComparer Instance = new();

        public bool Equals((Guid OrgId, string Name) x, (Guid OrgId, string Name) y) =>
            x.OrgId == y.OrgId && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((Guid OrgId, string Name) obj) =>
            HashCode.Combine(obj.OrgId, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
    }
}

/// <summary>Runs <see cref="GeminiProviderUpgrade"/> during Marten initial data population.</summary>
public sealed class GeminiProviderUpgradeInitialData(TimeProvider clock, ILogger<GeminiProviderUpgradeInitialData> log) : IInitialData
{
    public async Task Populate(IDocumentStore store, CancellationToken cancellation) =>
        await GeminiProviderUpgrade.RunAsync(store, clock, cancellation, log);
}
