using System.Text;
using Meshstead.Tools;

namespace Meshstead.Artifacts;

/// <summary>
/// The title a shared file shows in the chat. It is set by an agent, so it is cleaned before it is kept: no control or
/// invisible character (a line break, or a mark that reverses the text after it, could pass one name off as another),
/// no slash, and a length a card can hold.
/// </summary>
public static class ArtifactTitles
{
    /// <summary>The longest title, in characters.</summary>
    public const int MaxLength = 120;

    /// <summary>
    /// <paramref name="title"/> cleaned. When nothing is left of it, the cleaned <paramref name="fileName"/>; when nothing
    /// is left of that, <c>file</c>.
    /// </summary>
    public static string Clean(string? title, string fileName)
    {
        var cleaned = Normalize(title);
        if (cleaned.Length > 0)
        {
            return cleaned;
        }

        cleaned = Normalize(fileName);
        return cleaned.Length > 0 ? cleaned : "file";
    }

    private static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsControl(c) || IsHiddenMark(c))
            {
                continue;
            }

            builder.Append(c is '/' or '\\' ? '-' : c);
        }

        var clean = builder.ToString().Trim();
        // Trimmed again: the cut can leave a space at the end.
        return clean.Length <= MaxLength ? clean : clean[..TextCuts.End(clean, MaxLength)].TrimEnd();
    }

    // Zero-width marks, direction marks and overrides, invisible operators and isolates, the line and paragraph separators, and the byte-order mark.
    private static bool IsHiddenMark(char c) =>
        c is >= '\u200B' and <= '\u200F'
            or >= '\u202A' and <= '\u202E'
            or >= '\u2060' and <= '\u2064'
            or >= '\u2066' and <= '\u2069'
            or '\u2028' or '\u2029'
            or '\uFEFF';
}
