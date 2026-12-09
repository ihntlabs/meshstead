using System.Globalization;
using System.Text;

namespace Meshstead.Rooms;

/// <summary>A single user or agent reaction on a message.</summary>
public sealed record MessageReaction(string Emoji, AuthorKind ReactorKind, string ReactorId, DateTimeOffset At);

/// <summary>Validation and canonicalization for emoji reactions.</summary>
public static class EmojiReactions
{
    public const int MaxDistinctPerMessage = 20;
    public const int MaxLength = 32;

    private static readonly HashSet<char> CanonicalVs16Chars =
    [
        '\u2764', // ❤
        '\u2600', // ☀
        '\u2601', // ☁
        '\u260E', // ☎
        '\u2611', // ☑
        '\u261D', // ☝
        '\u263A', // ☺
        '\u2660', // ♠
        '\u2663', // ♣
        '\u2665', // ♥
        '\u2666', // ♦
        '\u2668', // ♨
        '\u267B', // ♻
        '\u26A0', // ⚠
        '\u26A1', // ⚡
        '\u2708', // ✈
        '\u2709', // ✉
        '\u270C', // ✌
        '\u270F', // ✏
        '\u2714', // ✔
        '\u2716', // ✖
        '\u2733', // ✳
        '\u2734', // ✴
        '\u2744', // ❄
        '\u2763', // ❣
        '\u27A1', // ➡
    ];

    /// <summary>
    /// Validates that <paramref name="raw"/> is a single emoji grapheme cluster and returns its canonical representation.
    /// </summary>
    public static bool TryNormalize(string? raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxLength) return false;

        var enumerator = StringInfo.GetTextElementEnumerator(trimmed);
        if (!enumerator.MoveNext() || enumerator.MoveNext()) return false;

        var runes = new List<Rune>();
        foreach (var rune in trimmed.EnumerateRunes())
            runes.Add(rune);

        if (runes.Count == 0) return false;

        var hasKeycap = runes.Any(r => r.Value == 0x20E3);
        var isSubdivisionFlag = IsSubdivisionFlagSequence(runes);
        var hasEmojiBearingCodePoint = false;

        for (var i = 0; i < runes.Count; i++)
        {
            var r = runes[i];
            var category = Rune.GetUnicodeCategory(r);

            if (category == UnicodeCategory.Control) return false;

            if (r.IsAscii)
            {
                var isValidKeycapBase = hasKeycap && (r.Value is '#' or '*' or (>= '0' and <= '9'));
                if (!isValidKeycapBase) return false;
            }

            if (category == UnicodeCategory.Format)
            {
                if (r.Value == 0x200D)
                {
                    if (i == 0 || i == runes.Count - 1 || runes[i - 1].Value == 0x200D || runes[i + 1].Value == 0x200D)
                        return false;
                }
                else if (isSubdivisionFlag && (r.Value is (>= 0xE0061 and <= 0xE007A) or 0xE007F))
                {
                    // Valid tag character inside a subdivision flag sequence.
                }
                else
                {
                    return false;
                }
            }

            if (category == UnicodeCategory.OtherSymbol
                || r.Value is >= 0x1F1E6 and <= 0x1F1FF
                || r.Value == 0x20E3)
            {
                hasEmojiBearingCodePoint = true;
            }
        }

        if (!hasEmojiBearingCodePoint) return false;

        var sb = new StringBuilder(trimmed.Length + 1);
        foreach (var r in runes)
        {
            if (r.Value == 0xFE0E) continue;
            sb.Append(r.ToString());
        }

        var result = sb.ToString();
        if (result.Length == 1 && CanonicalVs16Chars.Contains(result[0]))
            result += "\uFE0F";

        if (result.Length == 0 || result.Length > MaxLength) return false;

        normalized = result;
        return true;
    }

    private static bool IsSubdivisionFlagSequence(List<Rune> runes)
    {
        if (runes.Count < 3 || runes[0].Value != 0x1F3F4 || runes[^1].Value != 0xE007F)
            return false;

        for (var i = 1; i < runes.Count - 1; i++)
        {
            if (runes[i].Value is < 0xE0061 or > 0xE007A)
                return false;
        }

        return true;
    }
}
