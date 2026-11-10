using Meshstead.Providers;

namespace Meshstead.Web.Admin;

public static class ProviderConfiguration
{
    /// <summary>Reads <c>Meshstead:Providers:&lt;name&gt;</c> = { Kind, BaseUrl, ApiKey }.</summary>
    public static IReadOnlyDictionary<string, ProviderSettings> Read(IConfiguration config) =>
        config.GetSection("Meshstead:Providers").GetChildren()
            .Where(c => !string.IsNullOrWhiteSpace(c["Kind"]))
            .ToDictionary(c => c.Key, c => new ProviderSettings(c["Kind"]!, c["BaseUrl"], c["ApiKey"]), StringComparer.Ordinal);
}
