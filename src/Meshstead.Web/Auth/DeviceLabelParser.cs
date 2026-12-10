namespace Meshstead.Web.Auth;

/// <summary>
/// Parses an HTTP User-Agent header into a concise, bounded device label ("Browser on OS") without storing raw headers.
/// </summary>
public static class DeviceLabelParser
{
    public const int MaxLength = 64;
    public const string DefaultLabel = "Web browser";

    public static string Parse(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
            return DefaultLabel;

        var browser = DetectBrowser(userAgent);
        var os = DetectOs(userAgent);
        var label = (browser, os) switch
        {
            (not null, not null) => $"{browser} on {os}",
            (not null, null) => browser,
            (null, not null) => $"Browser on {os}",
            _ => DefaultLabel,
        };

        return label.Length <= MaxLength ? label : label[..MaxLength];
    }

    private static string? DetectBrowser(string ua)
    {
        if (ua.Contains("Edg/", StringComparison.OrdinalIgnoreCase) || ua.Contains("EdgiOS/", StringComparison.OrdinalIgnoreCase) || ua.Contains("EdgA/", StringComparison.OrdinalIgnoreCase))
            return "Edge";
        if (ua.Contains("OPR/", StringComparison.OrdinalIgnoreCase) || ua.Contains("Opera", StringComparison.OrdinalIgnoreCase))
            return "Opera";
        if (ua.Contains("Brave", StringComparison.OrdinalIgnoreCase))
            return "Brave";
        if (ua.Contains("Firefox/", StringComparison.OrdinalIgnoreCase) || ua.Contains("FxiOS/", StringComparison.OrdinalIgnoreCase))
            return "Firefox";
        if (ua.Contains("Chrome/", StringComparison.OrdinalIgnoreCase) || ua.Contains("CriOS/", StringComparison.OrdinalIgnoreCase))
            return "Chrome";
        if (ua.Contains("Safari/", StringComparison.OrdinalIgnoreCase))
            return "Safari";
        return null;
    }

    private static string? DetectOs(string ua)
    {
        if (ua.Contains("iPhone", StringComparison.OrdinalIgnoreCase) || ua.Contains("iPad", StringComparison.OrdinalIgnoreCase) || ua.Contains("iOS", StringComparison.OrdinalIgnoreCase))
            return "iOS";
        if (ua.Contains("Android", StringComparison.OrdinalIgnoreCase))
            return "Android";
        if (ua.Contains("CrOS", StringComparison.OrdinalIgnoreCase))
            return "ChromeOS";
        if (ua.Contains("Windows", StringComparison.OrdinalIgnoreCase))
            return "Windows";
        if (ua.Contains("Mac OS X", StringComparison.OrdinalIgnoreCase) || ua.Contains("Macintosh", StringComparison.OrdinalIgnoreCase))
            return "macOS";
        if (ua.Contains("Linux", StringComparison.OrdinalIgnoreCase))
            return "Linux";
        return null;
    }
}
