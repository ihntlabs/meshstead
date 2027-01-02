using Meshstead.Orgs;

namespace Meshstead.Providers;

/// <summary>
/// Resolves provider kind and base URL hints from <see cref="ProviderDirectory"/> for spend-cap evaluation
/// and per-row historical token pricing.
/// </summary>
public sealed class ProviderDirectoryPricingHints(ProviderDirectory directory) : IProviderPricingHints
{
    public async Task<ProviderPricingHint> GetProviderHintAsync(string provider, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(provider))
            return new ProviderPricingHint(null, null);

        var resolved = await directory.FindAsync(provider, ct);
        return resolved is null
            ? new ProviderPricingHint(null, null)
            : new ProviderPricingHint(resolved.Kind, resolved.BaseUrl);
    }

    public async Task<IReadOnlyDictionary<string, ProviderPricingHint>> GetProviderHintsAsync(CancellationToken ct = default)
    {
        var list = await directory.ListAsync(ct);
        var map = new Dictionary<string, ProviderPricingHint>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in list)
            map[p.Name] = new ProviderPricingHint(p.Kind, p.BaseUrl);
        return map;
    }
}
