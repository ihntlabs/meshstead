using System.Reflection;

namespace Meshstead.Web.Product;

/// <summary>
/// Formats the running Meshstead server's build version and short commit revision from assembly metadata.
/// </summary>
public static class AppVersion
{
    public static string Current { get; } = Format(
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    public static string Format(string? informationalVersion)
    {
        if (string.IsNullOrWhiteSpace(informationalVersion))
            return "dev";

        var trimmed = informationalVersion.Trim();
        var plus = trimmed.IndexOf('+', StringComparison.Ordinal);
        var rawVersion = (plus >= 0 ? trimmed[..plus] : trimmed).Trim().TrimStart('v', 'V');
        if (rawVersion.Length == 0)
            return "dev";

        var label = $"v{rawVersion}";
        if (plus < 0)
            return label;

        var meta = trimmed[(plus + 1)..].Trim();
        if (meta.Length == 0)
            return label;

        var shortMeta = meta.Length >= 7 && meta.All(char.IsAsciiHexDigit)
            ? meta[..7].ToLowerInvariant()
            : meta.Length > 12 ? meta[..12] : meta;

        return $"{label} ({shortMeta})";
    }
}
