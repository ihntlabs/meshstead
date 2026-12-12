using System.Text.RegularExpressions;

namespace Meshstead.Delivery;

/// <summary>
/// Formats notification titles and word-cut plain-text previews (max 200 characters) from markdown messages.
/// </summary>
public static partial class DeliveryText
{
    public const int DefaultMaxChars = 200;

    /// <summary>Converts markdown into a collapsed single-line plain preview cut on a word boundary.</summary>
    public static string PlainPreview(string? markdown, int maxChars = DefaultMaxChars)
    {
        if (string.IsNullOrWhiteSpace(markdown) || maxChars <= 0) return "";

        var text = markdown;
        // Replace markdown links [label](url) -> label
        text = MarkdownLinkRegex().Replace(text, "$1");
        // Strip fenced code block delimiters (```lang) and inline code backticks
        text = FencedCodeHeaderRegex().Replace(text, " ");
        text = text.Replace("`", "");
        // Strip heading prefixes and blockquote markers at line starts
        text = LinePrefixRegex().Replace(text, "");
        // Strip emphasis/strikethrough markers
        text = EmphasisRegex().Replace(text, "");
        // Collapse all whitespace into single spaces
        text = WhitespaceRegex().Replace(text, " ").Trim();

        if (text.Length <= maxChars) return text;
        if (maxChars == 1) return "…";

        var limit = maxChars - 1;
        var cut = text[..limit];
        var lastSpace = cut.LastIndexOf(' ');
        // Keep word boundary when it doesn't throw away almost the whole preview.
        if (lastSpace > limit / 3)
            cut = cut[..lastSpace];

        return cut.TrimEnd() + "…";
    }

    public static string JobPostTitle(string? agentName, string? jobName)
    {
        var agent = agentName?.Trim();
        var job = jobName?.Trim();
        if (!string.IsNullOrEmpty(agent) && !string.IsNullOrEmpty(job)) return $"{agent} · {job}";
        if (!string.IsNullOrEmpty(job)) return job;
        if (!string.IsNullOrEmpty(agent)) return agent;
        return "Scheduled";
    }

    public static string ApprovalTitle(string? agentName) =>
        string.IsNullOrWhiteSpace(agentName) ? "Approval needed" : $"{agentName.Trim()} needs your OK";

    public static string AgentReplyTitle(string? agentName, string? roomName, bool isSharedRoom)
    {
        var agent = string.IsNullOrWhiteSpace(agentName) ? "Agent" : agentName.Trim();
        if (isSharedRoom && !string.IsNullOrWhiteSpace(roomName))
            return $"{agent} in {roomName.Trim()}";
        return agent;
    }

    public static string JobNoticeTitle() => "Jobs";

    public static string PersonMentionTitle(string? senderName, string? roomName, bool isSharedRoom)
    {
        var sender = string.IsNullOrWhiteSpace(senderName) ? "Someone" : senderName.Trim();
        if (isSharedRoom && !string.IsNullOrWhiteSpace(roomName))
            return $"{sender} mentioned you in {roomName.Trim()}";
        return $"{sender} mentioned you";
    }

    public static string PersonMessageTitle(string? senderName, string? roomName, bool isSharedRoom)
    {
        var sender = string.IsNullOrWhiteSpace(senderName) ? "Someone" : senderName.Trim();
        if (isSharedRoom && !string.IsNullOrWhiteSpace(roomName))
            return $"{sender} in {roomName.Trim()}";
        return sender;
    }

    public static string BoardCardAssignedTitle(string? actorName, int cardNumber)
    {
        var actor = string.IsNullOrWhiteSpace(actorName) ? "Someone" : actorName.Trim();
        return $"{actor} assigned you card #{cardNumber}";
    }

    public static string BoardCardCommentedTitle(string? actorName, int cardNumber)
    {
        var actor = string.IsNullOrWhiteSpace(actorName) ? "Someone" : actorName.Trim();
        return $"{actor} commented on card #{cardNumber}";
    }

    [GeneratedRegex(@"!?\[([^\]]*)\]\([^)]+\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"```[^\r\n]*")]
    private static partial Regex FencedCodeHeaderRegex();

    [GeneratedRegex(@"(?m)^\s*(?:[>#*+-]+|\d+\.)\s+")]
    private static partial Regex LinePrefixRegex();

    [GeneratedRegex(@"[*_~]+")]
    private static partial Regex EmphasisRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
