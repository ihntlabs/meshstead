using System.Text;

namespace Meshstead.Channels.Discord;

/// <summary>
/// Formats Meshstead messages as native Discord Markdown and splits long messages into chunks <= 1950 characters
/// while preserving fenced code blocks across splits.
/// </summary>
public static class DiscordFormatter
{
    public const int MaxChunkChars = 1950;

    public static IReadOnlyList<string> FormatChunks(
        string title,
        string body,
        string? url = null,
        bool omitHeader = false,
        bool omitUrl = false,
        int maxChars = MaxChunkChars)
    {
        var header = !omitHeader && !string.IsNullOrWhiteSpace(title)
            ? $"**{title.Trim()}**"
            : "";
        var footer = !omitUrl ? TryBuildSafeLink(url) : "";

        var trimmedBody = (body ?? "").Replace("\r\n", "\n").Trim();
        if (string.IsNullOrEmpty(trimmedBody))
        {
            var single = Combine(header, "", footer);
            return string.IsNullOrEmpty(single) ? [] : [single];
        }

        var combinedAll = Combine(header, trimmedBody, footer);
        if (combinedAll.Length <= maxChars)
            return [combinedAll];

        var chunks = new List<string>();
        var remaining = trimmedBody;
        var isFirst = true;
        var openFenceLang = (string?)null;

        while (remaining.Length > 0)
        {
            var chunkHeader = isFirst ? header : "";
            var reopenPrefix = openFenceLang is not null ? $"```{openFenceLang}\n" : "";
            var overhead = (chunkHeader.Length > 0 ? chunkHeader.Length + 2 : 0)
                + reopenPrefix.Length
                + (footer.Length > 0 ? footer.Length + 2 : 0)
                + 8; // reserve room for closing ``` if split inside a code block

            var budget = Math.Max(64, maxChars - overhead);
            var take = FindSplitLength(remaining, budget);
            var piece = remaining[..take].TrimEnd();
            remaining = remaining[take..].TrimStart();

            if (piece.Length == 0 && remaining.Length > 0)
                continue;

            var bodyWithFence = reopenPrefix + piece;
            var nextFenceLang = TrackOpenFence(bodyWithFence);
            if (nextFenceLang is not null)
                bodyWithFence += "\n```";
            openFenceLang = nextFenceLang;

            var isLast = remaining.Length == 0;
            chunks.Add(Combine(chunkHeader, bodyWithFence, isLast ? footer : ""));
            isFirst = false;
        }

        if (chunks.Count == 0 && (!string.IsNullOrEmpty(header) || !string.IsNullOrEmpty(footer)))
            chunks.Add(Combine(header, "", footer));

        return chunks;
    }

    public static string FormatSimple(string title, string body, string? url = null)
    {
        var header = string.IsNullOrWhiteSpace(title) ? "" : $"**{title.Trim()}**";
        var footer = TryBuildSafeLink(url);
        var trimmedBody = (body ?? "").Replace("\r\n", "\n").Trim();
        var combined = Combine(header, trimmedBody, footer);
        return combined.Length <= MaxChunkChars ? combined : combined[..MaxChunkChars];
    }

    private static int FindSplitLength(string text, int budget)
    {
        if (text.Length <= budget)
            return text.Length;

        var window = text[..budget];
        var minKeep = budget / 3;

        var para = window.LastIndexOf("\n\n", StringComparison.Ordinal);
        if (para > minKeep) return para;

        var nl = window.LastIndexOf('\n');
        if (nl > minKeep) return nl;

        var space = window.LastIndexOf(' ');
        if (space > minKeep) return space;

        return budget;
    }

    private static string? TrackOpenFence(string text)
    {
        string? openLang = null;
        var lines = text.Split('\n');
        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.TrimStart();
            if (!trimmed.StartsWith("```", StringComparison.Ordinal))
                continue;

            if (openLang is null)
                openLang = trimmed[3..].Trim();
            else
                openLang = null;
        }
        return openLang;
    }

    private static string Combine(string header, string body, string footer)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(header)) sb.Append(header);
        if (!string.IsNullOrEmpty(body))
        {
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(body);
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
        return $"[Open in Meshstead](<{uri}>)";
    }
}
