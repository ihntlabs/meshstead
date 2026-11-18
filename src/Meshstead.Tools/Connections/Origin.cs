using System.Globalization;
using System.Net;

namespace Meshstead.Connections;

/// <summary>
/// Where a connection's secret may be sent: a scheme (<c>http</c> or <c>https</c>), a host and a port, nothing else. A connection
/// records its origins, and the secret goes to no other address. <see cref="TryParse"/> is the only way text becomes an origin, and it
/// makes one canonical form of every spelling of the same place (<see cref="ToString"/>), because that text is what is recorded,
/// listed and bound into the sealed secret: two spellings of one address must be one origin, and a spelling that .NET and the
/// connector could read as two different addresses is no origin at all.
/// <para>
/// Whether a plain <c>http</c> origin may be used is not decided here: that is the network classifier's
/// (<see cref="Meshstead.Tools.Reach.Classify"/>, which takes <see cref="IsHttps"/>), judged on the addresses the host answers.
/// </para>
/// </summary>
/// <param name="Scheme">Lower case <c>http</c> or <c>https</c>.</param>
/// <param name="Host">The host as <see cref="Meshstead.Tools.GuardedConnector.NormaliseHost"/> gives it: lower case, no trailing dot, a name in its
/// ASCII form, an address in its standard form (an IPv4-mapped IPv6 address as the IPv4 address it carries), an IPv6 address without brackets.</param>
/// <param name="Port">The explicit port, or the scheme's default (80, 443), from 1 to 65535.</param>
public readonly record struct Origin(string Scheme, string Host, int Port)
{
    /// <summary>The longest text <see cref="TryParse"/> reads, in characters.</summary>
    public const int MaxLength = 2048;

    /// <summary>True for <c>https</c>.</summary>
    public bool IsHttps => Scheme == "https";

    /// <summary>The canonical text: <c>scheme://host:port</c>, an IPv6 host in brackets, the port always written.</summary>
    public override string ToString() => $"{Scheme}://{(Host?.Contains(':') == true ? $"[{Host}]" : Host)}:{Port}";

    /// <summary>
    /// Reads an address a person typed as an origin. An absolute <c>http</c> or <c>https</c> address with a host and nothing after it
    /// but an optional <c>/</c>: no user-info, path, query or fragment; no space, control or invisible character (zero-width, bidi)
    /// inside it, and spaces only around it; at most <see cref="MaxLength"/> characters as typed. The host goes through <see cref="Meshstead.Tools.GuardedConnector.NormaliseHost"/>,
    /// so an IPv4 address in any form (<c>0x0a.0.0.20</c>, <c>167772180</c>) is its dotted-decimal standard form, and the port is the
    /// one in the address or the scheme's default. Refused as ambiguous: an IPv4 part written with a leading zero (<c>10.0.0.020</c> is
    /// octal to .NET and decimal to a person), with or without a trailing dot; a dotted number of two or three parts (<c>10.1</c> is
    /// <c>10.0.0.1</c> to .NET, and <c>192.168.1</c> is more often a typo than meant); anything but a port after an IPv6 address's
    /// <c>]</c>; a percent escape (which also writes a zoned IPv6 address); a port that is empty; and a name whose last part is a number.
    /// </summary>
    public static bool TryParse(string? text, out Origin origin)
    {
        origin = default;
        if (text is null || text.Length > MaxLength) return false;
        var s = text.Trim();
        if (s.Length == 0 || s.Any(IsNotPlainText)) return false;

        var https = s.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (!https && !s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return false;
        var rest = s[(https ? 8 : 7)..];

        // What follows the host: nothing, or a lone slash. A path, query or fragment is not an origin.
        var end = rest.IndexOfAny(['/', '?', '#']);
        var authority = end < 0 ? rest : rest[..end];
        if ((end < 0 ? "" : rest[end..]) is not ("" or "/")) return false;
        if (authority.Contains('@') || authority.Contains('%')) return false;
        // Uri reads "host:" as the default port, and a person who typed the colon meant a port.
        if (authority.EndsWith(':')) return false;
        // Uri ignores what follows an IPv6 address's "]" ([fd00::5]x reads as [fd00::5]): only a port may.
        if (authority.StartsWith('[') && authority[(authority.IndexOf(']') + 1)..] is { Length: > 0 } after && after[0] != ':') return false;

        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return false;
        var port = uri.Port;
        if (port is < 1 or > 65535) return false;

        // A number that .NET and the person could read as two addresses is refused, as typed (without its trailing dot, which the
        // host loses next) and as mapped (a fullwidth digit is an ASCII one only after the mapping).
        var typed = authority.StartsWith('[') ? EmbeddedIPv4(authority) : authority.Split(':')[0].TrimEnd('.');
        if (IsAmbiguousNumber(typed)) return false;

        var host = Meshstead.Tools.GuardedConnector.NormaliseHost(uri.Host);
        if (host is null || IsAmbiguousNumber(host)) return false;

        if (IPAddress.TryParse(host, out var address)) host = Meshstead.Tools.Reach.Standard(address).ToString();
        else if (EndsInANumber(host)) return false;

        origin = new Origin(https ? "https" : "http", host, port);
        return true;
    }

    // Whitespace, a control character and a format character (zero-width, bidi marks): none can be seen, so none is part of an
    // address a person meant.
    private static bool IsNotPlainText(char c) =>
        char.IsWhiteSpace(c) || char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format;

    // The dotted part at the end of a bracketed address (::ffff:10.0.0.20), or nothing: IPv6 groups may start with zeros, this part may not.
    private static string EmbeddedIPv4(string authority)
    {
        var close = authority.IndexOf(']');
        var inside = close < 0 ? "" : authority[1..close];
        var tail = inside[(inside.LastIndexOf(':') + 1)..];
        return tail.Contains('.') ? tail : "";
    }

    // Every part a number (decimal or 0x-hex), and either two or three parts, or a decimal part with a leading zero.
    private static bool IsAmbiguousNumber(string host)
    {
        var parts = host.Split('.');
        return parts.All(p => p.Length > 0 && (p.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? p.Length > 2 && p[2..].All(char.IsAsciiHexDigit) : p.All(char.IsAsciiDigit)))
            && (parts.Length is 2 or 3 || parts.Any(p => p.Length > 1 && p[0] == '0' && char.IsAsciiDigit(p[1])));
    }

    // A name whose last part is a number (10.0.0.300.5, example.123) could be read as an address in some spelling by something later
    // in the chain, and no host name ends in one.
    private static bool EndsInANumber(string host) => host.Split('.')[^1].All(char.IsAsciiDigit);
}
