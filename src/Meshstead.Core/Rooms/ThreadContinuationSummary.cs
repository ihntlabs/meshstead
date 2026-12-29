using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Meshstead.Tools;

namespace Meshstead.Rooms;

/// <summary>
/// Pure helper for naming linked continuation threads and building bounded, surrogate-safe handoff summaries
/// carried from a parent thread into a fresh stream (<see cref="ThreadContinuedFrom"/>).
/// </summary>
public static partial class ThreadContinuationSummary
{
    public const int MaxSummaryChars = 8_000;
    public const int MaxRecentMessages = 16;
    public const int MaxPerMessageChars = 600;
    public const string DefaultContinuedTitle = "Continued conversation";
    public const string ClearedOutput = "[tool output cleared]";
    private const string RecentMessagesSectionMarker = "\n## Recent messages\n";

    /// <summary>
    /// Suggests the default title for a continuation of <paramref name="sourceTitle"/>, bounded to
    /// <paramref name="maxLength"/> characters without splitting UTF-16 surrogate pairs.
    /// </summary>
    public static string DefaultTitleFor(string? sourceTitle, int maxLength = 200)
    {
        if (maxLength <= 0) return "";
        var trimmed = sourceTitle?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || string.Equals(trimmed, "New conversation", StringComparison.OrdinalIgnoreCase))
            return ClipSafe(DefaultContinuedTitle, maxLength);

        string baseTitle;
        string suffix;
        var match = ContinuationSuffixRegex().Match(trimmed);
        if (match.Success)
        {
            baseTitle = trimmed[..match.Index].TrimEnd();
            if (match.Groups[1].Success
                && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var num)
                && num is >= 1 and < int.MaxValue)
            {
                suffix = $" (cont. {num + 1})";
            }
            else
            {
                suffix = " (cont. 2)";
            }

            if (string.IsNullOrWhiteSpace(baseTitle))
                return ClipSafe(DefaultContinuedTitle, maxLength);
        }
        else
        {
            baseTitle = trimmed;
            suffix = " (cont.)";
        }

        if (suffix.Length >= maxLength)
            return ClipSafe(suffix.TrimStart(), maxLength);

        var baseBudget = maxLength - suffix.Length;
        var clippedBase = ClipSafe(baseTitle, baseBudget).TrimEnd();
        return clippedBase + suffix;
    }

    /// <summary>
    /// Builds a bounded (<c>&lt;= <see cref="MaxSummaryChars"/></c>) markdown handoff summary from an already
    /// audience-filtered <see cref="ConversationContext"/>, or returns <c>null</c> when there is neither a prior
    /// summary nor any eligible messages to carry forward.
    /// </summary>
    public static string? Build(
        string sourceTitle,
        ConversationContext context,
        Func<MessageRecord, string> authorName,
        bool includeOffRecord)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(authorName);

        var filtered = context.Messages
            .Where(m => (includeOffRecord || !m.OffRecord) && !string.IsNullOrWhiteSpace(m.Text))
            .ToList();

        var priorSummary = string.IsNullOrWhiteSpace(context.Summary?.Text)
            ? null
            : CollapseExcessBlankLines(context.Summary.Text.Trim());

        if (priorSummary is null && filtered.Count == 0)
            return null;

        var safeTitle = ClipSafe(
            NormalizeSingleLine(string.IsNullOrWhiteSpace(sourceTitle) ? "previous thread" : sourceTitle.Trim()),
            200);
        var sb = new StringBuilder();
        sb.Append("Continued from \"").Append(safeTitle).Append("\".");

        if (priorSummary is not null)
        {
            const string summaryHeader = "\n\n## Previous summary\n";
            var remainingTotal = MaxSummaryChars - sb.Length - summaryHeader.Length;
            var summaryBudget = filtered.Count > 0
                ? Math.Min(MaxSummaryChars - 2_000, remainingTotal)
                : remainingTotal;
            if (summaryBudget > 0)
            {
                var clippedSummary = ClipPriorSummary(priorSummary, summaryBudget);
                if (!string.IsNullOrEmpty(clippedSummary))
                    sb.Append(summaryHeader).Append(clippedSummary);
            }
        }

        if (filtered.Count > 0)
        {
            const string messagesHeader = "\n\n## Recent messages\n";
            var remaining = MaxSummaryChars - sb.Length - messagesHeader.Length;
            if (remaining > 0)
            {
                var selected = new List<string>(Math.Min(MaxRecentMessages, filtered.Count));
                var startIndex = Math.Max(0, filtered.Count - MaxRecentMessages);
                for (var i = filtered.Count - 1; i >= startIndex; i--)
                {
                    var message = filtered[i];
                    var author = NormalizeSingleLine(authorName(message));
                    if (string.IsNullOrWhiteSpace(author)) author = "Someone";
                    var body = FormatMessageBody(message);
                    var line = $"- {author}: {body}";
                    var needed = (selected.Count > 0 ? 1 : 0) + line.Length;
                    if (needed <= remaining)
                    {
                        selected.Add(line);
                        remaining -= needed;
                    }
                    else if (selected.Count == 0)
                    {
                        var clippedLine = ClipWithEllipsis(line, remaining);
                        if (!string.IsNullOrEmpty(clippedLine))
                            selected.Add(clippedLine);
                        break;
                    }
                    else
                    {
                        break;
                    }
                }

                if (selected.Count > 0)
                {
                    selected.Reverse();
                    sb.Append(messagesHeader);
                    for (var i = 0; i < selected.Count; i++)
                    {
                        if (i > 0) sb.Append('\n');
                        sb.Append(selected[i]);
                    }
                }
            }
        }

        var result = sb.ToString();
        return result.Length <= MaxSummaryChars ? result : ClipSafe(result, MaxSummaryChars);
    }

    private static string FormatMessageBody(MessageRecord message)
    {
        if (message.AuthorKind is AuthorKind.Job or AuthorKind.Process or AuthorKind.Subagent)
            return ClearedOutput;

        // Normalize newlines, indent every continuation line with two spaces so embedded "\n- Name:" or "\n## Heading"
        // cannot forge another speaker or markdown heading, then clip safely within MaxPerMessageChars.
        var normalized = CollapseExcessBlankLines(message.Text.Trim());
        var indented = normalized.Replace("\n", "\n  ", StringComparison.Ordinal);
        return ClipWithEllipsis(indented, MaxPerMessageChars);
    }

    private static string ClipPriorSummary(string priorSummary, int budget)
    {
        if (priorSummary.Length <= budget) return priorSummary;

        var markerIdx = priorSummary.IndexOf(RecentMessagesSectionMarker, StringComparison.Ordinal);
        if (markerIdx >= 0)
        {
            var firstNewline = priorSummary.IndexOf('\n');
            var introLine = firstNewline >= 0 ? priorSummary[..firstNewline].Trim() : priorSummary.Trim();
            introLine = ClipSafe(introLine, Math.Min(240, budget));
            var recentBody = priorSummary[(markerIdx + RecentMessagesSectionMarker.Length)..];
            const string sectionPrefix = "\n\n## Recent messages\n";
            var header = introLine + sectionPrefix;

            if (header.Length < budget && !string.IsNullOrWhiteSpace(recentBody))
            {
                var remaining = budget - header.Length;
                var entries = SplitRecentMessageEntries(recentBody);
                var selected = new List<string>(entries.Count);
                for (var i = entries.Count - 1; i >= 0; i--)
                {
                    var entry = entries[i];
                    var needed = (selected.Count > 0 ? 1 : 0) + entry.Length;
                    if (needed <= remaining)
                    {
                        selected.Add(entry);
                        remaining -= needed;
                    }
                    else if (selected.Count == 0)
                    {
                        var clipped = ClipWithEllipsis(entry, remaining);
                        if (!string.IsNullOrEmpty(clipped))
                            selected.Add(clipped);
                        break;
                    }
                    else
                    {
                        break;
                    }
                }

                if (selected.Count > 0)
                {
                    selected.Reverse();
                    return header + string.Join("\n", selected);
                }
            }
        }

        return ClipWithEllipsis(priorSummary, budget);
    }

    private static List<string> SplitRecentMessageEntries(string recentBody)
    {
        var lines = recentBody.Split('\n');
        var entries = new List<string>();
        var current = new StringBuilder();
        foreach (var line in lines)
        {
            if (line.StartsWith("- ", StringComparison.Ordinal) && current.Length > 0)
            {
                entries.Add(current.ToString());
                current.Clear();
            }
            if (current.Length > 0) current.Append('\n');
            current.Append(line);
        }
        if (current.Length > 0) entries.Add(current.ToString());
        return entries;
    }

    private static string ClipSafe(string text, int maxChars)
    {
        if (maxChars <= 0 || text.Length == 0) return "";
        if (text.Length <= maxChars) return text;
        var end = TextCuts.End(text, maxChars);
        return end <= 0 ? "" : text[..end];
    }

    private static string ClipWithEllipsis(string text, int maxChars)
    {
        if (maxChars <= 0 || text.Length == 0) return "";
        if (text.Length <= maxChars) return text;
        if (maxChars == 1) return "…";
        var clipped = ClipSafe(text, maxChars - 1).TrimEnd();
        return clipped + "…";
    }

    private static string NormalizeSingleLine(string text) =>
        WhitespaceRunRegex().Replace(text.Replace('\r', ' ').Replace('\n', ' '), " ").Trim();

    private static string CollapseExcessBlankLines(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return ExcessiveNewlinesRegex().Replace(normalized, "\n\n");
    }

    [GeneratedRegex(@"(?:^|\s+)\(cont\.(?:\s+(\d+))?\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContinuationSuffixRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRunRegex();

    [GeneratedRegex(@"\n{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex ExcessiveNewlinesRegex();
}
