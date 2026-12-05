using System.Text;
using System.Text.RegularExpressions;

namespace Meshstead.Channels.Slack;

/// <summary>
/// Formats Meshstead messages as Slack mrkdwn + Block Kit blocks and splits long messages
/// into chunks <= 2900 characters while preserving fenced code blocks across splits.
/// </summary>
public static partial class SlackFormatter
{
    public const int MaxChunkChars = 2900;

    public static IReadOnlyList<string> FormatChunks(
        string title,
        string body,
        string? url = null,
        bool omitHeader = false,
        bool omitUrl = false,
        int maxChars = MaxChunkChars)
    {
        var header = !omitHeader && !string.IsNullOrWhiteSpace(title)
            ? $"*{EscapeMrkdwnText(title.Trim())}*"
            : "";
        var footer = !omitUrl ? TryBuildSafeLink(url) : "";

        var normalizedBody = ToSlackMrkdwn((body ?? "").Replace("\r\n", "\n").Trim());
        if (string.IsNullOrEmpty(normalizedBody))
        {
            var single = Combine(header, "", footer);
            return string.IsNullOrEmpty(single) ? [] : [single];
        }

        var combinedAll = Combine(header, normalizedBody, footer);
        if (combinedAll.Length <= maxChars)
            return [combinedAll];

        var chunks = new List<string>();
        var remaining = normalizedBody;
        var isFirst = true;
        var openFenceLang = (string?)null;

        while (remaining.Length > 0)
        {
            var chunkHeader = isFirst ? header : "";
            var reopenPrefix = openFenceLang is not null ? $"```{openFenceLang}\n" : "";
            var overhead = (chunkHeader.Length > 0 ? chunkHeader.Length + 2 : 0)
                + reopenPrefix.Length
                + (footer.Length > 0 ? footer.Length + 2 : 0)
                + 8;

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
        var header = string.IsNullOrWhiteSpace(title) ? "" : $"*{EscapeMrkdwnText(title.Trim())}*";
        var footer = TryBuildSafeLink(url);
        var normalizedBody = ToSlackMrkdwn((body ?? "").Replace("\r\n", "\n").Trim());
        var combined = Combine(header, normalizedBody, footer);
        return combined.Length <= MaxChunkChars ? combined : combined[..MaxChunkChars];
    }

    public static object[]? BuildBlocks(string text, IReadOnlyList<ChannelActionButton>? buttons)
    {
        if (buttons is not { Count: > 0 })
            return null;

        var elements = buttons
            .Take(25)
            .Select((b, idx) => BuildButtonElement(b, idx))
            .ToArray();

        return
        [
            new
            {
                type = "section",
                text = new
                {
                    type = "mrkdwn",
                    text = text.Length <= 3000 ? text : text[..3000],
                },
            },
            new
            {
                type = "actions",
                elements,
            },
        ];
    }

    private static object BuildButtonElement(ChannelActionButton button, int index)
    {
        var actionId = !string.IsNullOrWhiteSpace(button.Data)
            ? ClipId(button.Data, index)
            : $"action_{index}";
        var style = ResolveButtonStyle(button.Data);

        if (style is not null)
        {
            return new
            {
                type = "button",
                text = new { type = "plain_text", text = ClipLabel(button.Label), emoji = true },
                action_id = actionId,
                value = button.Data,
                style,
            };
        }

        return new
        {
            type = "button",
            text = new { type = "plain_text", text = ClipLabel(button.Label), emoji = true },
            action_id = actionId,
            value = button.Data,
        };
    }

    private static string? ResolveButtonStyle(string data)
    {
        if (data.StartsWith("ap:g:", StringComparison.Ordinal)) return "primary";
        if (data.StartsWith("ap:d:", StringComparison.Ordinal)) return "danger";
        return null;
    }

    private static string ClipLabel(string label)
    {
        var trimmed = string.IsNullOrWhiteSpace(label) ? "Action" : label.Trim();
        return trimmed.Length <= 75 ? trimmed : trimmed[..75];
    }

    private static string ClipId(string data, int index)
    {
        var trimmed = data.Trim();
        if (trimmed.Length <= 255)
            return trimmed;
        return $"{trimmed[..240]}:{index}";
    }

    /// <summary>Converts common Markdown (**bold**, [label](url)) to Slack mrkdwn outside code spans.</summary>
    internal static string ToSlackMrkdwn(string input)
    {
        if (string.IsNullOrEmpty(input))
            return "";

        var sb = new StringBuilder(input.Length);
        var lines = input.Split('\n');
        var inFence = false;

        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) sb.Append('\n');
            var line = lines[i];
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                sb.Append(line);
                continue;
            }

            if (inFence)
            {
                sb.Append(line);
                continue;
            }

            sb.Append(ConvertInlineLine(line));
        }

        return sb.ToString();
    }

    private static string ConvertInlineLine(string line)
    {
        // Split around inline code `...` so we don't rewrite inside code spans.
        var parts = line.Split('`');
        for (var i = 0; i < parts.Length; i += 2)
        {
            var segment = parts[i];
            segment = MarkdownLinkRegex().Replace(segment, m =>
            {
                var label = m.Groups[1].Value;
                var href = m.Groups[2].Value.Trim();
                if (Uri.TryCreate(href, UriKind.Absolute, out var uri)
                    && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    return $"<{uri}|{label}>";
                }
                return m.Value;
            });
            segment = BoldRegex().Replace(segment, "*$1*");
            parts[i] = segment;
        }
        return string.Join('`', parts);
    }

    private static string EscapeMrkdwnText(string text) =>
        text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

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

            openLang = openLang is null ? trimmed[3..].Trim() : null;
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
        return $"<{uri}|Open in Meshstead>";
    }

    [GeneratedRegex(@"\[([^\]]+)\]\(([^)\s]+)\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"\*\*(.+?)\*\*")]
    private static partial Regex BoldRegex();
}
