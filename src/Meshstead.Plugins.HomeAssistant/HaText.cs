using System.Globalization;
using System.Text;
using Meshstead.Tools;

namespace Meshstead.Plugins.HomeAssistant;

/// <summary>Home Assistant's own text (a home's name, a state, a friendly name, an error) as it may reach the model or a stored record.</summary>
internal static class HaText
{
    /// <summary>
    /// <paramref name="text"/> as one line: control characters, line and paragraph breaks and other spaces become one space, invisible
    /// format characters (text-direction marks and isolates, zero-width spaces and joiners, the byte-order mark) are dropped, runs of
    /// spaces become one and the ends are trimmed; then it is cut to at most <paramref name="max"/> UTF-16 units, never between the
    /// halves of a surrogate pair (a stored account is encoded as strict UTF-8, which refuses half a pair). Null gives empty text.
    /// </summary>
    public static string Flat(string? text, int max)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
        if (string.IsNullOrEmpty(text)) return "";

        var kept = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category == UnicodeCategory.Format) continue;
            if (category is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator || Rune.IsWhiteSpace(rune))
                kept.Append(' ');
            else
                kept.Append(rune.ToString());
        }
        var line = string.Join(' ', kept.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= max ? line : line[..TextCuts.End(line, max)].TrimEnd();
    }
}
