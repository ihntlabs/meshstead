using System.Text.RegularExpressions;

namespace Meshstead.Tools;

/// <summary>
/// How a service's hits are shaped before the model reads them. The agent module counts every <c>http(s)://</c> run in a
/// result as an address the turn has seen (<see cref="UrlText.Extract"/>), and <c>web_fetch</c> opens a seen address
/// without asking. So a hit's address line is made its only address: a title or snippet keeps no scheme, and an address
/// that repeats what was searched for, or carries something shaped like a key, is left out. Otherwise a service (or a
/// page it indexed) could make an address the agent composed look like one it was given.
/// </summary>
public static class SearchHits
{
    public const int MaxTitleChars = 200;
    public const int MaxSnippetChars = 400;

    /// <summary>The shortest query that an address is checked for repeating; a shorter one would match ordinary addresses.</summary>
    public const int MinRepeatChars = 8;

    // The start of every run UrlText.Extract reads as an address, with its options, so that whatever it would match is taken
    // out. Non-backtracking: a snippet may be long and hostile.
    private static readonly Regex Scheme = new("https?://",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex Spaces = new(@"\s+", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>
    /// The hits of <paramref name="raw"/> as the model is shown them, in order, at most <paramref name="count"/>:
    /// <list type="number">
    /// <item>The title and snippet are reduced to text (<see cref="HtmlText.From"/>, which decodes entities), put on one
    /// line, and lose every <c>http://</c> and <c>https://</c> (ignoring case, again until none is left), so that no address
    /// in them can be read as one. Then the title is cut to <see cref="MaxTitleChars"/> and the snippet to
    /// <see cref="MaxSnippetChars"/>. An empty title becomes the address's host.</item>
    /// <item>The address is <see cref="UrlText.Normalize">normalized</see>, as the turn's seen addresses are. A hit is left
    /// out when it does not normalize; when any form of it (<see cref="KeyShapes.Forms"/>) looks like a key; or when it
    /// repeats <paramref name="query"/>, that is, the query (trimmed, lower-cased, its white space read as one space) is
    /// <see cref="MinRepeatChars"/> or more characters and is found in a form of the address, lower-cased, with or
    /// without each <c>+</c> read as a space.</item>
    /// <item>A second hit with the same address is left out, and a hit left out does not count towards
    /// <paramref name="count"/>.</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<SearchHit> Shape(IEnumerable<SearchHit> raw, string query, int count)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(query);
        var hits = new List<SearchHit>();
        if (count <= 0) return hits;

        var words = Words(query);
        var repeat = words.Length >= MinRepeatChars ? words : null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hit in raw)
        {
            if (hit is null || UrlText.Normalize(hit.Url) is not { } url) continue;
            if (LeftOut(hit.Url.Trim(), url, repeat)) continue;
            if (!seen.Add(url)) continue;

            var title = Text(hit.Title, MaxTitleChars);
            if (title.Length == 0) title = new Uri(url).Host;
            hits.Add(new SearchHit(title, url, Text(hit.Snippet, MaxSnippetChars)));
            if (hits.Count == count) break;
        }
        return hits;
    }

    private static bool LeftOut(string given, string url, string? repeat)
    {
        // As given too: a key in the host is upper-case only there.
        var forms = KeyShapes.Forms(given).Concat(KeyShapes.Forms(url)).Distinct(StringComparer.Ordinal).ToList();
        if (forms.Any(KeyShapes.LooksLikeAKey)) return true;
        if (repeat is null) return false;
        foreach (var form in forms)
        {
            if (Words(form).Contains(repeat, StringComparison.Ordinal)) return true;
            if (Words(form.Replace('+', ' ')).Contains(repeat, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>Trimmed, lower-cased, with every run of white space one space.</summary>
    private static string Words(string text) => Spaces.Replace(text.Trim(), " ").ToLowerInvariant();

    private static string Text(string? html, int max)
    {
        // Decoded before the schemes come out, so that "https&#58;//" is a scheme by then; joined with a space, so that two
        // lines can't join into one.
        var text = HtmlText.From(html ?? "").Replace('\n', ' ');
        // Again until none is left: taking one out can join what was around it into another ("hthttps://tps://").
        while (Scheme.IsMatch(text)) text = Scheme.Replace(text, "");
        text = Spaces.Replace(text, " ").Trim();
        return text.Length <= max ? text : text[..TextCuts.End(text, max)].TrimEnd();
    }
}
