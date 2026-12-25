using System.Globalization;
using System.Text;

namespace Meshstead.Secrets;

/// <summary>
/// Strips invisible, tag, bidi-override, filler, line/paragraph separator, and control Unicode runes
/// while preserving tabs (<c>\t</c>), newlines (<c>\n</c>, <c>\r</c>), and valid non-invisible text including
/// surrogate-pair emojis. Used before secret scanning to defeat zero-width secret-splitting evasion
/// (for example <c>s\u200Bk-proj-...</c>) and after cleaning to strip any residual smuggling runes.
/// </summary>
public static class InvisibleUnicode
{
    /// <summary>Returns <c>true</c> if <paramref name="text"/> contains any invisible/control rune removed by <see cref="Sanitize"/>.</summary>
    public static bool ContainsInvisible(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var rune in text.EnumerateRunes())
            if (IsInvisible(rune)) return true;
        return false;
    }

    /// <summary>
    /// Removes all invisible/tag/bidi/filler/control runes from <paramref name="text"/> (preserving <c>\t</c>, <c>\n</c>, <c>\r</c>).
    /// Returns the original string instance when no invisible runes are present.
    /// </summary>
    public static string Sanitize(string text)
    {
        if (string.IsNullOrEmpty(text) || !ContainsInvisible(text)) return text;

        Span<char> buffer = stackalloc char[2];
        var builder = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsInvisible(rune)) continue;
            var written = rune.EncodeToUtf16(buffer);
            builder.Append(buffer[..written]);
        }
        return builder.ToString();
    }

    private static bool IsInvisible(Rune rune)
    {
        var value = rune.Value;

        // Preserve horizontal tab, line feed, and carriage return.
        if (value is '\t' or '\n' or '\r') return false;

        // Plane-14 tag characters (U+E0000..U+E007F) and Variation Selectors Supplement (U+E0100..U+E01EF).
        if (value is (>= 0xE0000 and <= 0xE007F) or (>= 0xE0100 and <= 0xE01EF)) return true;

        // Mongolian Free Variation Selectors and Vowel Separator (U+180B..U+180F).
        if (value is >= 0x180B and <= 0x180F) return true;

        // Hangul fillers used to smuggle invisible whitespace.
        if (value is 0x115F or 0x1160 or 0x3164 or 0xFFA0) return true;

        // Format (Cf: ZWSP/ZWNJ/ZWJ/bidi overrides & isolates/WJ/BOM/soft hyphen),
        // LineSeparator (Zl), ParagraphSeparator (Zp), and C0/C1 Control (Cc).
        var category = Rune.GetUnicodeCategory(rune);
        return category is UnicodeCategory.Format
            or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator
            or UnicodeCategory.Control;
    }
}
