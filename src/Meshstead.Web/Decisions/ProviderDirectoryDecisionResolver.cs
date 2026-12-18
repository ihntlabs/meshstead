using Meshstead.Decisions;
using Meshstead.Providers;

namespace Meshstead.Web.Decisions;

/// <summary>
/// Resolves a named Google Gemini provider from <see cref="ProviderDirectory"/> for System-One decision classification.
/// </summary>
public sealed class ProviderDirectoryDecisionResolver(ProviderDirectory providers) : IDecisionProviderResolver
{
    public async Task<ResolvedDecisionProvider> ResolveGeminiProviderAsync(string providerName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(providerName))
            return new ResolvedDecisionProvider(null, null, Found: false, SupportedKind: false, KeyUnreadable: false);

        var resolved = await providers.FindAsync(providerName.Trim(), ct);
        if (resolved is null)
            return new ResolvedDecisionProvider(null, null, Found: false, SupportedKind: false, KeyUnreadable: false);

        var supported = string.Equals(resolved.Kind, ProviderKinds.Gemini, StringComparison.Ordinal);
        return new ResolvedDecisionProvider(
            resolved.BaseUrl,
            resolved.ApiKey,
            Found: true,
            SupportedKind: supported,
            KeyUnreadable: resolved.KeyUnreadable);
    }
}
