using System.Net;
using System.Text;
using System.Text.RegularExpressions;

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
