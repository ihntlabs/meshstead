using System.Globalization;
using System.Net;

namespace Meshstead.Vault;

/// <summary>
/// Strict <c>scheme://host:port</c> origin parsing, canonicalization, and matching for inline vault blind-fill.
/// Matches <c>Meshstead.Connections.Origin</c> canonicalization rules without depending on <c>Meshstead.Tools</c>.
/// </summary>
public static class VaultOrigin
{
    public const int MaxLength = 2048;

    /// <summary>
    /// Parses an explicit <c>http</c> or <c>https</c> origin (no path beyond optional <c>/</c>, no query, fragment, userinfo,
    /// or percent-escapes) into canonical <c>scheme://host:port</c> form.
    /// </summary>
    public static bool TryParseAllowedOrigin(string? text, out string canonical, out string? error)
    {
        canonical = "";
        error = null;
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxLength)
        {
            error = "Allowed origin must be an http:// or https:// origin (for example, https://panel.example.com:2222).";
            return false;
        }

        var s = text.Trim();
        if (s.Length == 0 || s.Any(IsNotPlainText))
        {
            error = "Allowed origin contains invalid characters.";
            return false;
        }

        if (!TryExtractOriginCore(s, requireOriginOnly: true, out canonical))
        {
            error = $"Invalid allowed origin \"{s}\". Specify only scheme, host, and optional port (for example, https://example.com or https://panel.example.com:2222).";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Extracts the canonical <c>scheme://host:port</c> origin from a full <c>http://</c> or <c>https://</c> URL (allowing path,
    /// query, and fragment, while still rejecting userinfo, control characters, percent-escapes in the authority, and ambiguous hosts).
    /// </summary>
    public static bool TryExtractUrlOrigin(string? rawUrl, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrWhiteSpace(rawUrl) || rawUrl.Length > MaxLength * 4) return false;
        var s = rawUrl.Trim();
        if (s.Length == 0 || s.Any(IsNotPlainText)) return false;
        return TryExtractOriginCore(s, requireOriginOnly: false, out canonical);
    }

    /// <summary>
    /// Strict scheme + host + port check: returns true only when <paramref name="urlOrOrigin"/> yields a valid canonical
    /// origin that exactly matches one of <paramref name="allowedOrigins"/> (canonicalized).
    /// </summary>
    public static bool IsOriginAllowed(string? urlOrOrigin, IReadOnlyCollection<string> allowedOrigins)
    {
        if (allowedOrigins.Count == 0 || !TryExtractUrlOrigin(urlOrOrigin, out var actual))
            return false;

        foreach (var allowed in allowedOrigins)
        {
            if (TryParseAllowedOrigin(allowed, out var canonicalAllowed, out _)
                && string.Equals(actual, canonicalAllowed, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryExtractOriginCore(string s, bool requireOriginOnly, out string canonical)
    {
        canonical = "";
        var https = s.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (!https && !s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return false;
        var rest = s[(https ? 8 : 7)..];

        var end = rest.IndexOfAny(['/', '?', '#']);
        var authority = end < 0 ? rest : rest[..end];
        var suffix = end < 0 ? "" : rest[end..];
        if (requireOriginOnly && suffix is not ("" or "/")) return false;
        if (authority.Length == 0 || authority.Contains('@') || authority.Contains('%')) return false;
        if (authority.EndsWith(':')) return false;
        if (authority.StartsWith('[') && authority[(authority.IndexOf(']') + 1)..] is { Length: > 0 } after && after[0] != ':')
            return false;

        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return false;
        var port = uri.Port;
        if (port is < 1 or > 65535) return false;

        var typed = authority.StartsWith('[') ? EmbeddedIPv4(authority) : authority.Split(':')[0].TrimEnd('.');
        if (IsAmbiguousNumber(typed)) return false;

        var host = NormaliseHost(uri.Host);
        if (host is null || IsAmbiguousNumber(host)) return false;

        if (IPAddress.TryParse(host, out var address))
            host = (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
        else if (EndsInANumber(host))
            return false;

        var scheme = https ? "https" : "http";
        canonical = $"{scheme}://{(host.Contains(':') ? $"[{host}]" : host)}:{port}";
        return true;
    }

    private static string? NormaliseHost(string? host)
    {
        var h = host?.Trim().TrimEnd('.');
        if (string.IsNullOrEmpty(h)) return null;
        if (h.Length > 2 && h[0] == '[' && h[^1] == ']') h = h[1..^1];
        if (IPAddress.TryParse(h, out var address)) return address.ToString();
        try
        {
            return new IdnMapping().GetAscii(h).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool IsNotPlainText(char c) =>
        char.IsWhiteSpace(c) || char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format;

    private static string EmbeddedIPv4(string authority)
    {
        var close = authority.IndexOf(']');
        var inside = close < 0 ? "" : authority[1..close];
        var tail = inside[(inside.LastIndexOf(':') + 1)..];
        return tail.Contains('.') ? tail : "";
    }

    private static bool IsAmbiguousNumber(string host)
    {
        var parts = host.Split('.');
        return parts.All(p => p.Length > 0 && (p.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? p.Length > 2 && p[2..].All(char.IsAsciiHexDigit) : p.All(char.IsAsciiDigit)))
            && (parts.Length is 2 or 3 || parts.Any(p => p.Length > 1 && p[0] == '0' && char.IsAsciiDigit(p[1])));
    }

    private static bool EndsInANumber(string host) => host.Split('.')[^1].All(char.IsAsciiDigit);
}
