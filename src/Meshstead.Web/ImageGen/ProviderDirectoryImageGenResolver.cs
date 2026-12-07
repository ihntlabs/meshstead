using Meshstead.ImageGen;
using Meshstead.Providers;

namespace Meshstead.Web.ImageGen;

/// <summary>
/// Resolves a named OpenAI-compatible provider from <see cref="ProviderDirectory"/> for image generation.
/// </summary>
public sealed class ProviderDirectoryImageGenResolver(ProviderDirectory providers) : IImageGenProviderResolver
{
    public async Task<ResolvedImageGenProvider> ResolveAsync(string providerName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(providerName))
            return new ResolvedImageGenProvider(null, null, Found: false, SupportedKind: false, KeyUnreadable: false);

        var resolved = await providers.FindAsync(providerName.Trim(), ct);
        if (resolved is null)
            return new ResolvedImageGenProvider(null, null, Found: false, SupportedKind: false, KeyUnreadable: false);

        var supported = string.Equals(resolved.Kind, ProviderKinds.OpenAiCompatible, StringComparison.Ordinal);
        return new ResolvedImageGenProvider(
            resolved.BaseUrl,
            resolved.ApiKey,
            Found: true,
            SupportedKind: supported,
            KeyUnreadable: resolved.KeyUnreadable);
    }
}
