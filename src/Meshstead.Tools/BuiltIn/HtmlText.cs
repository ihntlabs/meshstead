using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Meshstead.Secrets;

namespace Meshstead.Tools;

/// <summary>Reduces an HTML page to its readable text, for a model to read.</summary>
public static class HtmlText
{
    // Non-backtracking: the input is a stranger's page of up to 2 MB, and these must run in linear time on anything.
    private const RegexOptions Safe = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

    // Scripts, styles and comments, with what is inside them. One left open runs to the end of the page.
    private static readonly Regex Hidden = new(
        @"<script\b.*?(</script\s*>|\z)|<style\b.*?(</style\s*>|\z)|<!--.*?(-->|\z)", Safe | RegexOptions.Singleline);

    // Tags that break a line, so "<p>a</p><p>b</p>" reads as two lines and not "ab".
    private static readonly Regex Block = new(
        @"</?(p|div|br|hr|li|ul|ol|dl|dt|dd|h[1-6]|tr|td|th|table|thead|tbody|section|article|header|footer|nav|aside|main|blockquote|pre|title|form|figure|figcaption)\b[^>]*>",
        Safe);

    // Any other tag, opening or closing, and declarations such as <!doctype html>. A lone "<" in text is left alone.
    private static readonly Regex Tag = new(@"<[a-z/!?][^>]*>", Safe);

    // Every start tag: its name, then its attributes up to the ">" that ends it, where a quoted value (which may hold ">")
    // runs to its closing quote or the end of the page. Matched tag by tag, so an "<a" inside another tag's attribute value
    // is part of that tag and never an anchor. Built from Safe, never a [GeneratedRegex]: a backtracking match over a
    // hostile 2 MB page of "<a <a <a ..." would run for minutes.
    private static readonly Regex StartTag = new(
        """<([a-z][^\t\n\f\r />]*)((?:[^>"']|"[^"]*(?:"|\z)|'[^']*(?:'|\z))*)(?:>|\z)""", Safe | RegexOptions.Singleline);

    /// <summary>
    /// The text of <paramref name="html"/>: scripts, styles, comments and tags dropped, entities such as
    /// <c>&amp;amp;</c> decoded, and whitespace collapsed (runs of spaces to one space, blank lines removed).
    /// </summary>
    public static string From(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        var text = Hidden.Replace(html, " ");
        text = Block.Replace(text, "\n");
        text = Tag.Replace(text, "");
        // Decoded only now, so that an escaped "&lt;b&gt;" in the text is shown and not taken for a tag.
        text = WebUtility.HtmlDecode(text);
        return Collapse(text);
    }

    /// <summary>
    /// The page's links, from its HTML with its scripts, styles and comments taken out: the <c>href</c> attribute of every
    /// <c>&lt;a&gt;</c> tag (a real attribute of that tag, never <c>data-href</c> nor "href=" inside another attribute's
    /// value, and the first when it is given twice), entity-decoded, resolved against
    /// <paramref name="page"/> (the final address after redirects). Only http and https links are kept, and a link
    /// that carries a key shape (<see cref="KeyShapes.LooksLikeAKey"/> on any of <see cref="KeyShapes.Forms"/>) is left
    /// out, so the result never names an address it must not name. The first occurrence of each, in document order,
    /// up to <see cref="WebFetchTool.MaxLinks"/> of them.
    /// </summary>
    public static IReadOnlyList<string> Links(string html, Uri page)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(page);
        var links = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // What a reader never sees is no link: an address only in a comment or a script is not one the page gave.
        var visible = Hidden.Replace(html, " ");
        foreach (Match match in StartTag.Matches(visible))
        {
            if (!match.Groups[1].Value.Equals("a", StringComparison.OrdinalIgnoreCase)) continue;
            if (Href(match.Groups[2].Value) is not { } href) continue;
            var value = WebUtility.HtmlDecode(href).Trim();
            if (value.Length == 0) continue;
            if (!Uri.TryCreate(page, value, out var link)) continue;
            if (link.Scheme != Uri.UriSchemeHttp && link.Scheme != Uri.UriSchemeHttps) continue;
            if (string.IsNullOrEmpty(link.Host)) continue;
            var absolute = link.AbsoluteUri;
            if (KeyShapes.Forms(absolute).Any(KeyShapes.LooksLikeAKey)) continue;
            if (!seen.Add(absolute)) continue;
            links.Add(absolute);
            if (links.Count == WebFetchTool.MaxLinks) break;
        }
        return links;
    }

    /// <summary>
    /// The value of the first <c>href</c> attribute among a start tag's <paramref name="attributes"/>, read as HTML reads
    /// them: a name runs to white space, "/" or "="; a value is quoted (to its closing quote) or bare (to white space).
    /// Null when there is none, or it has no value. Linear in the length of the tag.
    /// </summary>
    private static string? Href(string attributes)
    {
        static bool Space(char c) => c is ' ' or '\t' or '\n' or '\f' or '\r';
        var a = attributes;
        var i = 0;
        while (i < a.Length)
        {
            while (i < a.Length && (Space(a[i]) || a[i] == '/')) i++;
            if (i == a.Length) break;
            // A name's first character may be anything, "=" included; after that it ends at white space, "/" or "=".
            var start = i++;
            while (i < a.Length && !Space(a[i]) && a[i] != '/' && a[i] != '=') i++;
            var name = a[start..i];
            while (i < a.Length && Space(a[i])) i++;
            string? value = null;
            if (i < a.Length && a[i] == '=')
            {
                i++;
                while (i < a.Length && Space(a[i])) i++;
                if (i < a.Length && a[i] is '"' or '\'')
                {
                    var quote = a[i++];
                    var from = i;
                    while (i < a.Length && a[i] != quote) i++;
                    value = a[from..i];
                    if (i < a.Length) i++;
                }
                else
                {
                    var from = i;
                    while (i < a.Length && !Space(a[i])) i++;
                    value = a[from..i];
                }
            }
            // The first href is the one a browser follows; any later one is ignored.
            if (name.Equals("href", StringComparison.OrdinalIgnoreCase)) return value;
        }
        return null;
    }

    private static string Collapse(string text)
    {
        var lines = new StringBuilder(text.Length);
        foreach (var raw in text.Split('\n'))
        {
            var line = new StringBuilder(raw.Length);
            var space = false;
            foreach (var c in raw)
            {
                if (char.IsWhiteSpace(c) || char.IsControl(c))
                {
                    space = line.Length > 0;
                    continue;
                }
                if (space) line.Append(' ');
                space = false;
                line.Append(c);
            }
            if (line.Length == 0) continue;
            if (lines.Length > 0) lines.Append('\n');
            lines.Append(line);
        }
        return lines.ToString();
    }
}
