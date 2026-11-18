using System.Text;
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

    /// <summary>How many times its limit a raw title or snippet may be before it is cut, ahead of any other step.</summary>
    public const int RawFactor = 16;

    /// <summary>How many times a title or snippet is decoded and stripped before it is taken to be hostile and left empty.</summary>
    public const int MaxPasses = 8;

    // The start of every run UrlText.Extract reads as an address, with its options, so that whatever it would match is taken
    // out. Non-backtracking: a snippet may be long and hostile.
    private static readonly Regex Scheme = new("https?://",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex Spaces = new(@"\s+", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>
    /// The hits of <paramref name="raw"/> as the model is shown them, in order, at most <paramref name="count"/>:
    /// <list type="number">
    /// <item>The title and snippet are first cut to <see cref="RawFactor"/> times their limit, so that no answer can make
    /// the rest slow. Then they are reduced to text (<see cref="HtmlText.From"/>, which decodes entities) and lose every
    /// <c>http://</c> and <c>https://</c> (ignoring case, again until none is left), so that no address in them can be read
    /// as one. That is repeated until a pass changes nothing, so that escaped markup (<c>&amp;lt;iframe&amp;gt;</c>, once or
    /// twice escaped) is taken out as a tag once it is decoded, and a scheme made only by that is removed too; a field still
    /// changing after <see cref="MaxPasses"/> passes is left empty. Then they are put on one line, the title is cut to
    /// <see cref="MaxTitleChars"/> and the snippet to <see cref="MaxSnippetChars"/>. An empty title becomes the address's host.</item>
    /// <item>The address is <see cref="UrlText.Normalize">normalized</see>, as the turn's seen addresses are. A hit is left
    /// out when it does not normalize; when any form of it (<see cref="KeyShapes.Forms"/>, as given and as normalized)
    /// looks like a key; or when it repeats <paramref name="query"/>, that is, the query (trimmed, lower-cased, each
    /// <c>+</c> read as a space, and its white space read as one space) is <see cref="MinRepeatChars"/> or more characters
    /// and is found in a form of the address, lower-cased, with or without each <c>+</c> read as a space.</item>
    /// <item>The address is written as its line (<see cref="AddressLine"/>): with the characters that would stop or end it as
    /// <see cref="UrlText.Extract"/> reads it percent-encoded, so that the address seen in the line is the address the line
    /// is. A hit whose line still would not read back as itself is left out.</item>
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

        // A "+" is read as a space on both sides: a service form-encodes a "+" in the query as %2B and a space as "+", so
        // "abc+def ghi" comes back as "abc+def+ghi", which only matches once both are read as spaces.
        var words = Words(query.Replace('+', ' '));
        var repeat = words.Length >= MinRepeatChars ? words : null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hit in raw)
        {
            if (hit is null || UrlText.Normalize(hit.Url) is not { } url) continue;
            if (LeftOut(hit.Url.Trim(), url, repeat)) continue;
            if (AddressLine(url) is not { } line) continue;
            if (!seen.Add(line)) continue;

            var title = Text(hit.Title, MaxTitleChars);
            if (title.Length == 0) title = new Uri(url).Host;
            hits.Add(new SearchHit(title, line, Text(hit.Snippet, MaxSnippetChars)));
            if (hits.Count == count) break;
        }
        return hits;
    }

    private static bool LeftOut(string given, string url, string? repeat)
    {
        // As given, for a key in the host, which is upper-case only there; and as normalized, for a key in a Unicode host,
        // whose ASCII characters run together only in its punycode spelling.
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

    /// <summary>
    /// <paramref name="url"/> (normalized) as it is written on its line, so that the one address <see cref="UrlText.Extract"/>
    /// reads back from the line is the one <c>web_fetch</c> compares when it is given the line as it stands. Extract stops a run
    /// at <c>'</c> and trims a trailing <c>. , ; : ! ? ) ] }</c>, so <c>( ) ' , ;</c> are percent-encoded wherever they are and a
    /// trailing <c>.</c> is too (<c>%2E</c>, which <see cref="UrlText.Normalize"/> reads as <c>.</c> again). Web servers commonly
    /// read each encoded form as the character, so the line names what the service gave. Null when the line would still not be read
    /// back as itself (a trailing <c>?</c>, <c>!</c>, <c>:</c> or <c>]</c>, whose encoding could change what it names): the
    /// hit is then left out, so that no hit can make a shorter address count as seen.
    /// </summary>
    private static string? AddressLine(string url)
    {
        var line = new StringBuilder(url.Length + 8);
        foreach (var c in url)
            line.Append(c switch
            {
                '(' => "%28",
                ')' => "%29",
                '\'' => "%27",
                ',' => "%2C",
                ';' => "%3B",
                _ => c.ToString(),
            });
        if (line[^1] == '.')
        {
            line.Length--;
            line.Append("%2E");
        }
        return ReadsBack(line.ToString());
    }

    private static string? ReadsBack(string line) =>
        UrlText.Normalize(line) is { } read && UrlText.Extract(line) is { Count: 1 } seen && seen.Contains(read) ? line : null;

    /// <summary>Trimmed, lower-cased, with every run of white space one space.</summary>
    private static string Words(string text) => Spaces.Replace(text.Trim(), " ").ToLowerInvariant();

    // Again until none is left: taking one out can join what was around it into another ("hthttps://tps://"). It never takes
    // out a line's end, so two lines can't join into one.
    private static string WithoutSchemes(string text)
    {
        while (Scheme.IsMatch(text)) text = Scheme.Replace(text, "");
        return text;
    }

    private static string Text(string? html, int max)
    {
        // Cut first: each pass below is linear and nested schemes ("htht...https://...tps://tps://") take one pass a layer,
        // so an uncut field of 1 MB would take tens of seconds. A cut can't make a scheme: the removal still comes after.
        var raw = html ?? "";
        if (raw.Length > max * RawFactor) raw = raw[..TextCuts.End(raw, max * RawFactor)];
        // Reduced to text and cleared of schemes until a pass changes nothing. One pass is not enough: HtmlText.From decodes
        // last (so that a page's "&lt;b&gt;" shows as text), which leaves a service's escaped markup as literal "<iframe ...>"
        // in the text, and "&amp;lt;" is "&lt;" after one decode. A search extract is no page: whatever tag-shaped text decoding
        // leaves is taken out too, and a scheme that only appears once a tag is gone ("ht&lt;b&gt;tp://", "https&#58;//") is
        // removed by the pass that finds it. Each pass shrinks the text, so MaxPasses is only a cap on what a hostile field may
        // cost; one still changing at the cap is no honest extract and is left empty.
        var text = raw;
        for (var pass = 0; ; pass++)
        {
            if (pass == MaxPasses) return "";
            var next = WithoutSchemes(HtmlText.From(text));
            if (next == text) break;
            text = next;
        }
        // Every run of white space, line ends included, becomes one space: one line.
        text = Spaces.Replace(text, " ").Trim();
        return text.Length <= max ? text : text[..TextCuts.End(text, max)].TrimEnd();
    }
}
