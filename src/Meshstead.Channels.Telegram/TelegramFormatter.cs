using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Meshstead.Channels.Telegram;

/// <summary>
/// Converts Markdown into safe Telegram Bot API HTML and splits long messages cleanly into chunks <= 3900 characters.
/// </summary>
public static partial class TelegramFormatter
{
    public const int MaxChunkChars = 3900;

    public static IReadOnlyList<string> FormatChunks(
        string title,
        string body,
        string? url = null,
        bool omitHeader = false,
        bool omitUrl = false,
        int maxChars = MaxChunkChars)
    {
        var header = !omitHeader && !string.IsNullOrWhiteSpace(title)
            ? $"<b>{WebUtility.HtmlEncode(title.Trim())}</b>"
            : "";
        var footer = !omitUrl ? TryBuildSafeLink(url) : "";

        var trimmedBody = (body ?? "").Trim();
        if (string.IsNullOrEmpty(trimmedBody))
        {
            var single = Combine(header, "", footer);
            return string.IsNullOrEmpty(single) ? [] : [single];
        }

        var htmlAll = MarkdownToHtml(trimmedBody);
        var combinedAll = Combine(header, htmlAll, footer);
        if (combinedAll.Length <= maxChars)
            return [combinedAll];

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

            if (piece.Length == 0 && remaining.Length > 0)
                continue;

            var isLast = remaining.Length == 0;
            var htmlPiece = MarkdownToHtml(piece);
            chunks.Add(Combine(chunkHeader, htmlPiece, isLast ? footer : ""));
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
        var htmlBody = MarkdownToHtml((body ?? "").Trim());
        var combined = Combine(header, htmlBody, footer);
        return combined.Length <= MaxChunkChars ? combined : combined[..MaxChunkChars];
    }

    public static string MarkdownToHtml(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return "";

        var input = markdown.Replace("\r\n", "\n");
        var blocks = new List<string>();

        string Stash(string html)
        {
            var idx = blocks.Count;
            blocks.Add(html);
            return $"\u0001STASH{idx}\u0002";
        }

        // 1. Stash fenced code blocks first so inner characters/markdown are untouched.
        input = FencedCodeRegex().Replace(input, m =>
        {
            var lang = m.Groups[1].Value.Trim();
            var code = WebUtility.HtmlEncode(m.Groups[2].Value.TrimEnd('\n'));
            var safeLang = SafeLangRegex().IsMatch(lang) ? lang : "";
            return !string.IsNullOrEmpty(safeLang)
                ? Stash($"<pre><code class=\"language-{safeLang}\">{code}</code></pre>")
                : Stash($"<pre><code>{code}</code></pre>");
        });

        // 2. Stash inline code spans.
        input = InlineCodeRegex().Replace(input, m =>
            Stash($"<code>{WebUtility.HtmlEncode(m.Groups[1].Value)}</code>"));

        // 3. Stash markdown links (allowing http/https only) before HTML-encoding general prose.
        input = MarkdownLinkRegex().Replace(input, m =>
        {
            var label = m.Groups[1].Value;
            var href = m.Groups[2].Value.Trim();
            if (!Uri.TryCreate(href, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return label;
            }
            return Stash($"<a href=\"{WebUtility.HtmlEncode(uri.ToString())}\">{WebUtility.HtmlEncode(label)}</a>");
        });

        // 4. HTML-encode remaining text.
        var encoded = WebUtility.HtmlEncode(input);

        // 5. Block-level formatting (headings & blockquotes).
        var lines = encoded.Split('\n');
        var sb = new StringBuilder(encoded.Length + 64);
        var quoteBuffer = new List<string>();

        void FlushQuotes()
        {
            if (quoteBuffer.Count == 0) return;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("<blockquote>").Append(string.Join('\n', quoteBuffer)).Append("</blockquote>");
            quoteBuffer.Clear();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (BlockquoteLineRegex().Match(line) is { Success: true } qm)
            {
                quoteBuffer.Add(qm.Groups[1].Value);
                continue;
            }

            FlushQuotes();
            if (sb.Length > 0) sb.Append('\n');

            if (HeadingLineRegex().Match(line) is { Success: true } hm)
                sb.Append($"<b>{hm.Groups[1].Value.Trim()}</b>");
            else
                sb.Append(line);
        }
        FlushQuotes();

        var html = sb.ToString();

        // 6. Inline emphasis formatting (bold, strike, italic).
        html = BoldDoubleAsteriskRegex().Replace(html, "<b>$1</b>");
        html = BoldDoubleUnderscoreRegex().Replace(html, "<b>$1</b>");
        html = StrikeRegex().Replace(html, "<s>$1</s>");
        html = ItalicAsteriskRegex().Replace(html, "<i>$1</i>");

        // 7. Restore stashed HTML blocks & inline links/code.
        for (var i = blocks.Count - 1; i >= 0; i--)
            html = html.Replace($"\u0001STASH{i}\u0002", blocks[i], StringComparison.Ordinal);

        return html.Trim();
    }

    private static int FindRawSplitLength(string text, int htmlBudget)
    {
        if (MarkdownToHtml(text).Length <= htmlBudget)
            return text.Length;

        var maxRaw = Math.Min(text.Length, htmlBudget);
        while (maxRaw > 1 && MarkdownToHtml(text[..maxRaw]).Length > htmlBudget)
        {
            var excess = MarkdownToHtml(text[..maxRaw]).Length - htmlBudget;
            maxRaw = Math.Max(1, maxRaw - Math.Max(1, excess / 2));
        }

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

    private static string Combine(string header, string htmlBody, string footer)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(header)) sb.Append(header);
        if (!string.IsNullOrEmpty(htmlBody))
        {
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(htmlBody);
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

    [GeneratedRegex(@"```([^\n`]*)\n([\s\S]*?)```", RegexOptions.CultureInvariant)]
    private static partial Regex FencedCodeRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_+#.-]{1,24}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeLangRegex();

    [GeneratedRegex(@"`([^`\r\n]+)`", RegexOptions.CultureInvariant)]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\(([^)\s]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"^#{1,6}\s+(.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex HeadingLineRegex();

    [GeneratedRegex(@"^&gt;\s?(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex BlockquoteLineRegex();

    [GeneratedRegex(@"\*\*([^\n*](?:[^\n]*?[^\n*])?)\*\*", RegexOptions.CultureInvariant)]
    private static partial Regex BoldDoubleAsteriskRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])__([^\n_](?:[^\n]*?[^\n_])?)__(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex BoldDoubleUnderscoreRegex();

    [GeneratedRegex(@"~~([^\n~](?:[^\n]*?[^\n~])?)~~", RegexOptions.CultureInvariant)]
    private static partial Regex StrikeRegex();

    [GeneratedRegex(@"(?<!\*)\*([^\s*\n](?:[^\n*]*?[^\s*\n])?)\*(?!\*)", RegexOptions.CultureInvariant)]
    private static partial Regex ItalicAsteriskRegex();
}
