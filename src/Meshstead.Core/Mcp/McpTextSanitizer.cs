using System.Globalization;
using System.Text;

namespace Meshstead.Mcp;

/// <summary>
/// Strips invisible, steganographic, and non-whitespace control Unicode characters from untrusted MCP tool metadata,
/// responses, and error messages while preserving normal text, whitespace (<c>\t</c>, <c>\n</c>, <c>\r</c>), and emoji.
/// </summary>
public static class McpTextSanitizer
{
    public static string Sanitize(string? text) => Sanitize(text, out _);

    public static string Sanitize(string? text, out int strippedCount)
    {
        strippedCount = 0;
        if (text is null) return "";
        if (text.Length == 0) return text;

        var needsAction = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Classify(rune) != RuneAction.Keep)
            {
                needsAction = true;
                break;
            }
        }

        if (!needsAction) return text;

        var sb = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            switch (Classify(rune))
            {
                case RuneAction.Keep:
                    sb.Append(rune);
                    break;
                case RuneAction.Newline:
                    sb.Append('\n');
                    strippedCount++;
                    break;
                case RuneAction.Strip:
                    strippedCount++;
                    break;
            }
        }

        return sb.ToString();
    }

    private enum RuneAction { Keep, Strip, Newline }

    private static RuneAction Classify(Rune rune)
    {
        var v = rune.Value;
        if (v is 0x2028 or 0x2029)
            return RuneAction.Newline;

        if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
            return RuneAction.Strip;

        // Variation Selectors Supplement (U+E0100..U+E01EF) used in variation-selector smuggling
        if (v is >= 0xE0100 and <= 0xE01EF)
            return RuneAction.Strip;

        // Non-whitespace C0/C1 control characters
        if ((v <= 0x1F && v is not (0x09 or 0x0A or 0x0D)) || v is >= 0x7F and <= 0x9F)
            return RuneAction.Strip;

        return RuneAction.Keep;
    }
}
