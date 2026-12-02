using System.Net;
using System.Text;

namespace Meshstead.Channels.Telegram;

/// <summary>
/// Escapes text for Telegram HTML mode and splits long messages cleanly into chunks <= 3900 characters.
/// </summary>
public static class TelegramFormatter
{
    public const int MaxChunkChars = 3900;

    public static IReadOnlyList<string> FormatChunks(string title, string body, string? url = null, int maxChars = MaxChunkChars)
    {
        var header = string.IsNullOrWhiteSpace(title) ? "" : $"<b>{WebUtility.HtmlEncode(title.Trim())}</b>";
        var footer = TryBuildSafeLink(url);

        var trimmedBody = (body ?? "").Trim();
        if (string.IsNullOrEmpty(trimmedBody))
        {
            var single = Combine(header, "", footer);
            return string.IsNullOrEmpty(single) ? [] : [single];
        }

        // First try everything in one chunk.
        var encodedAll = WebUtility.HtmlEncode(trimmedBody);
        var combinedAll = Combine(header, encodedAll, footer);
        if (combinedAll.Length <= maxChars)
            return [combinedAll];

        // Multi-chunk split on raw body, bounding each chunk's encoded length + overhead <= maxChars.
        var chunks = new List<string>();
        var remaining = trimmedBody;
        var isFirst = true;

        while (remaining.Length > 0)
        {
            var chunkHeader = isFirst ? header : "";
            var overhead = (chunkHeader.Length > 0 ? chunkHeader.Length + 2 : 0) + (footer.Length > 0 ? footer.Length + 2 : 0);
            var budget = Math.Max(64, maxChars - overhead);

            var take = FindRawSplitLength(remaining, budget);
            var piece = remaining[..take].TrimEnd();
            remaining = remaining[take..].TrimStart();

            // Safeguard: never create an empty piece if TrimEnd/TrimStart consumed everything.
            if (piece.Length == 0 && remaining.Length > 0)
                continue;

            var isLast = remaining.Length == 0;
            var encodedPiece = WebUtility.HtmlEncode(piece);
            chunks.Add(Combine(chunkHeader, encodedPiece, isLast ? footer : ""));
            isFirst = false;
        }

        if (chunks.Count == 0 && (!string.IsNullOrEmpty(header) || !string.IsNullOrEmpty(footer)))
            chunks.Add(Combine(header, "", footer));

        return chunks;
    }

    public static string FormatSimple(string title, string body, string? url = null)
    {
        var header = string.IsNullOrWhiteSpace(title) ? "" : $"<b>{WebUtility.HtmlEncode(title.Trim())}</b>";
        var footer = TryBuildSafeLink(url);
        var encodedBody = WebUtility.HtmlEncode((body ?? "").Trim());
        var combined = Combine(header, encodedBody, footer);
        return combined.Length <= MaxChunkChars ? combined : combined[..MaxChunkChars];
    }

    private static int FindRawSplitLength(string text, int encodedBudget)
    {
        if (WebUtility.HtmlEncode(text).Length <= encodedBudget)
            return text.Length;

        // Upper-bound raw length starting from encodedBudget, shrinking until HtmlEncode fits.
        var maxRaw = Math.Min(text.Length, encodedBudget);
        while (maxRaw > 1 && WebUtility.HtmlEncode(text[..maxRaw]).Length > encodedBudget)
        {
            var excess = WebUtility.HtmlEncode(text[..maxRaw]).Length - encodedBudget;
            maxRaw = Math.Max(1, maxRaw - Math.Max(1, excess / 2));
        }

        // Prefer natural boundaries inside the fitting window.
        var window = text[..maxRaw];
        var minKeep = maxRaw / 3;

        var para = window.LastIndexOf("\n\n", StringComparison.Ordinal);
        if (para > minKeep) return para;

        var nl = window.LastIndexOf('\n');
        if (nl > minKeep) return nl;

        var space = window.LastIndexOf(' ');
        if (space > minKeep) return space;

        return maxRaw;
    }

    private static string Combine(string header, string encodedBody, string footer)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(header)) sb.Append(header);
        if (!string.IsNullOrEmpty(encodedBody))
        {
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(encodedBody);
        }
        if (!string.IsNullOrEmpty(footer))
        {
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(footer);
        }
        return sb.ToString();
    }

    private static string TryBuildSafeLink(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return "";
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return "";
        return $"<a href=\"{WebUtility.HtmlEncode(uri.ToString())}\">Open in Meshstead</a>";
    }
}
