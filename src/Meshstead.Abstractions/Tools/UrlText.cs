using System.Text.RegularExpressions;

namespace Meshstead.Tools;

/// <summary>
/// The one way a web address is read, by the agent module when it lists the addresses a turn has seen and by
/// <c>web_fetch</c> when it reads its own argument: both use <see cref="Normalize"/>, so the two can't disagree about
/// whether an address is one that was seen.
/// </summary>
public static class UrlText
{
    /// <summary>The longest address that is read at all.</summary>
    public const int MaxLength = 2_048;

    // Non-backtracking: this runs over a person's message and a page's text, both of which may be long and hostile.
    private static readonly Regex Run = new("""https?://[^\s<>"'`]+""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly char[] Trailing = ['.', ',', ';', ':', '!', '?', ')', ']', '}'];

    /// <summary>
    /// <paramref name="url"/> trimmed (of every kind of white space), as <see cref="Uri.AbsoluteUri"/> spells it: lower-case
    /// scheme and host, default port dropped, path, query and fragment kept; and its host in punycode
    /// (<see cref="Uri.IdnHost"/>), so a Unicode host and its punycode spelling are one address, and a look-alike host is
    /// shown as what it is. Null unless it is an absolute http or https
    /// address with a host, of at most <see cref="MaxLength"/> characters as given and as spelled.
    /// </summary>
    public static string? Normalize(string? url)
    {
        if (url is null) return null;
        var trimmed = url.Trim();
        if (trimmed.Length is 0 or > MaxLength) return null;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)) return null;
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return null;
        if (string.IsNullOrEmpty(parsed.Host)) return null;
        var absolute = parsed.Host == parsed.IdnHost ? parsed.AbsoluteUri
            : new UriBuilder(parsed) { Host = parsed.IdnHost }.Uri.AbsoluteUri;
        return absolute.Length <= MaxLength ? absolute : null;
    }

    /// <summary>
    /// Every address in <paramref name="text"/>: each run that starts <c>http://</c> or <c>https://</c> and goes up to white
    /// space or one of <c>&lt; &gt; " ' `</c>, with any <c>. , ; : ! ? ) ] }</c> at its end trimmed, then
    /// <see cref="Normalize">normalized</see>. Runs that don't normalize are dropped.
    /// </summary>
    public static IReadOnlySet<string> Extract(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Run.Matches(text))
        {
            if (Normalize(match.Value.TrimEnd(Trailing)) is { } url) found.Add(url);
        }
        return found;
    }
}
